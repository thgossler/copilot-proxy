// (c) Copyright Thomas Gossler, 2026
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using CopilotProxy.Services;

namespace CopilotProxy.Hosting;

internal sealed record ResolvedTlsCertificate(
    X509Certificate2 Certificate,
    string Source,
    bool Generated,
    bool Persisted);

/// <summary>
/// Resolves HTTPS certificates from files, certificate stores, or the ASP.NET Core developer store.
/// </summary>
internal static class TlsCertificateProvider
{
    public static async Task TrustDeveloperCertificateAsync(
        ProxyOptions options,
        CancellationToken cancellationToken)
    {
        if (!options.Tls.TrustDeveloperCertificate)
        {
            return;
        }

        ValidateDeveloperCertificateTrustOptions(options);
        await RunTrustCommandAsync(CreateTrustDeveloperCertificateStartInfo(), cancellationToken);
    }

    internal static async Task RunTrustCommandAsync(
        ProcessStartInfo startInfo,
        CancellationToken cancellationToken)
    {
        Process process;
        try
        {
            process = Process.Start(startInfo)
                ?? throw new InvalidOperationException("Failed to start the .NET developer-certificate command.");
        }
        catch (Win32Exception exception)
        {
            throw new InvalidOperationException(
                "The dotnet CLI is required to create and trust the standard development certificate. " +
                "Run 'dotnet dev-certs https --trust' manually or provide a certificate file.",
                exception);
        }

        using (process)
        {
            await WaitForTrustCommandAsync(process, cancellationToken);
        }
    }

    internal static async Task WaitForTrustCommandAsync(
        Process process,
        CancellationToken cancellationToken)
    {
        var exitTask = process.WaitForExitAsync(CancellationToken.None);
        if (!cancellationToken.CanBeCanceled)
        {
            await exitTask;
            ThrowIfTrustCommandFailed(process);
            return;
        }

        var cancellationTask = Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        var completedTask = await Task.WhenAny(exitTask, cancellationTask);
        if (completedTask == exitTask)
        {
            await exitTask;
            ThrowIfTrustCommandFailed(process);
            return;
        }

        var killedForCancellation = false;
        if (!process.HasExited)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                killedForCancellation = true;
                await exitTask;
            }
            catch (Exception cleanupException) when (
                cleanupException is InvalidOperationException or
                Win32Exception or
                NotSupportedException or
                AggregateException)
            {
                if (!process.HasExited)
                {
                    throw new InvalidOperationException(
                        "The trust process could not be terminated after cancellation.",
                        cleanupException);
                }
            }
        }

        if (!killedForCancellation && process.HasExited)
        {
            await exitTask;
            ThrowIfTrustCommandFailed(process);
        }

        throw new OperationCanceledException(cancellationToken);
    }

    internal static void ThrowIfTrustCommandFailed(Process process)
    {
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException(
                $"The .NET developer-certificate trust command failed with exit code {process.ExitCode}. " +
                "Complete the trust prompt and retry, or provide --tls-certificate-path.");
        }
    }

    public static ResolvedTlsCertificate Resolve(
        ProxyOptions options,
        Func<string, string?> passwordPrompt)
    {
        var tls = options.Tls;
        var certificatePath = NormalizeOptionalPath(tls.CertificatePath);
        var keyPath = NormalizeOptionalPath(tls.CertificateKeyPath);
        var thumbprint = NormalizeThumbprint(tls.CertificateThumbprint);

        if (!string.IsNullOrEmpty(certificatePath) && !string.IsNullOrEmpty(thumbprint))
        {
            throw new InvalidOperationException(
                "TLS certificate path and certificate store thumbprint cannot be used together.");
        }

        if (tls.CertificateSubjectAlternativeNames.Length > 0 &&
            (!string.IsNullOrEmpty(certificatePath) || !string.IsNullOrEmpty(thumbprint)))
        {
            throw new InvalidOperationException(
                "--tls-certificate-san can only be used when generating a self-signed certificate.");
        }

        if (!string.IsNullOrEmpty(keyPath) && string.IsNullOrEmpty(certificatePath))
        {
            throw new InvalidOperationException(
                "--tls-certificate-key-path requires --tls-certificate-path.");
        }

        if (!string.IsNullOrEmpty(certificatePath))
        {
            var certificate = LoadCertificateFile(
                certificatePath,
                keyPath,
                tls.CertificatePassword,
                passwordPrompt);
            return new ResolvedTlsCertificate(certificate, certificatePath, Generated: false, Persisted: false);
        }

        if (!string.IsNullOrEmpty(thumbprint))
        {
            var (storeName, storeLocation) = ParseStoreOptions(tls);
            var certificate = LoadCertificateFromStore(thumbprint, storeName, storeLocation);
            return new ResolvedTlsCertificate(
                certificate,
                $"{storeLocation}/{storeName} thumbprint {certificate.Thumbprint}",
                Generated: false,
                Persisted: false);
        }

        var developmentCertificate = TryFindDevelopmentCertificate(
            options.Host,
            tls.CertificateSubjectAlternativeNames,
            requireStandardDeveloperCertificate: tls.TrustDeveloperCertificate);
        if (developmentCertificate != null)
        {
            return DescribeDevelopmentCertificate(
                developmentCertificate,
                tls.CertificateSubjectAlternativeNames.Length > 0);
        }

        if (tls.TrustDeveloperCertificate)
        {
            throw new InvalidOperationException(
                "The standard .NET developer certificate could not be found after the trust command completed.");
        }

        var generatedCertificate = CreateSelfSignedCertificate(
            options.Host,
            DateTimeOffset.UtcNow,
            tls.CertificateSubjectAlternativeNames);
        var persisted = TryPersistGeneratedCertificate(generatedCertificate);
        return new ResolvedTlsCertificate(
            generatedCertificate,
            "generated self-signed certificate",
            Generated: true,
            Persisted: persisted);
    }

    internal static ProcessStartInfo CreateTrustDeveloperCertificateStartInfo()
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet",
            UseShellExecute = false
        };
        startInfo.ArgumentList.Add("dev-certs");
        startInfo.ArgumentList.Add("https");
        startInfo.ArgumentList.Add("--trust");
        foreach (var key in startInfo.Environment.Keys
            .Where(key => key.Equals("COPILOT_PROXY_ACCESS_KEY", StringComparison.OrdinalIgnoreCase) ||
                key.Equals("COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD", StringComparison.OrdinalIgnoreCase))
            .ToArray())
        {
            startInfo.Environment.Remove(key);
        }

        return startInfo;
    }

    internal static void ValidateDeveloperCertificateTrustOptions(ProxyOptions options)
    {
        var tls = options.Tls;
        if (!tls.TrustDeveloperCertificate)
        {
            return;
        }

        if (!string.Equals(options.Host.Trim('[', ']'), "localhost", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "--tls-trust-dev-certificate requires --host localhost because that name is guaranteed across supported .NET developer certificates.");
        }

        if (!string.IsNullOrWhiteSpace(tls.CertificatePath) ||
            !string.IsNullOrWhiteSpace(tls.CertificateKeyPath) ||
            !string.IsNullOrWhiteSpace(tls.CertificateThumbprint) ||
            tls.CertificateSubjectAlternativeNames.Length > 0)
        {
            throw new InvalidOperationException(
                "--tls-trust-dev-certificate cannot be combined with a certificate file, key, thumbprint, or custom SAN.");
        }
    }

    internal static ResolvedTlsCertificate DescribeDevelopmentCertificate(
        X509Certificate2 certificate,
        bool hasCustomSubjectAlternativeNames)
    {
        var generated = IsProxyGeneratedCertificate(certificate);
        return new ResolvedTlsCertificate(
            certificate,
            generated
                ? hasCustomSubjectAlternativeNames
                    ? "persisted generated certificate matching requested TLS SANs"
                    : "persisted generated self-signed certificate"
                : "ASP.NET Core HTTPS development certificate",
            Generated: generated,
            Persisted: true);
    }

    internal static X509Certificate2 CreateSelfSignedCertificate(
        string? host,
        DateTimeOffset now,
        IEnumerable<string>? additionalNames = null)
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=Copilot Proxy",
            rsa,
            HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(
            certificateAuthority: false,
            hasPathLengthConstraint: false,
            pathLengthConstraint: 0,
            critical: true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment,
            critical: true));

        var enhancedKeyUsages = new OidCollection
        {
            new Oid("1.3.6.1.5.5.7.3.1", "TLS Web Server Authentication")
        };
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(enhancedKeyUsages, critical: false));
        request.CertificateExtensions.Add(CreateSubjectAlternativeNames(host, additionalNames));
        request.CertificateExtensions.Add(new X509Extension(DevelopmentCertificateOid, [0x06], critical: false));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, critical: false));

        using var original = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(1));
        return X509CertificateLoader.LoadPkcs12(
            original.Export(X509ContentType.Pkcs12),
            password: null,
            PrivateKeyStorageFlags);
    }

    private static X509Certificate2 LoadCertificateFile(
        string certificatePath,
        string? keyPath,
        string? suppliedPassword,
        Func<string, string?> passwordPrompt)
    {
        if (!File.Exists(certificatePath))
        {
            throw new FileNotFoundException("The TLS certificate file was not found.", certificatePath);
        }

        if (!string.IsNullOrEmpty(keyPath) && !File.Exists(keyPath))
        {
            throw new FileNotFoundException("The TLS certificate private-key file was not found.", keyPath);
        }

        var certificate = IsPemFile(certificatePath, keyPath)
            ? LoadPemCertificate(certificatePath, keyPath, suppliedPassword, passwordPrompt)
            : LoadPkcs12Certificate(certificatePath, suppliedPassword, passwordPrompt);
        EnsureUsableCertificate(certificate, certificatePath);
        return certificate;
    }

    private static X509Certificate2 LoadPkcs12Certificate(
        string path,
        string? suppliedPassword,
        Func<string, string?> passwordPrompt)
    {
        try
        {
            return X509CertificateLoader.LoadPkcs12FromFile(
                path,
                suppliedPassword,
                PrivateKeyStorageFlags);
        }
        catch (CryptographicException exception) when (string.IsNullOrEmpty(suppliedPassword))
        {
            var password = passwordPrompt("TLS certificate password: ");
            if (password == null)
            {
                throw new InvalidOperationException(
                    $"The PFX/P12 certificate '{path}' could not be loaded without a password. " +
                    "Supply COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD or --tls-certificate-password in a non-interactive process.",
                    exception);
            }

            try
            {
                return X509CertificateLoader.LoadPkcs12FromFile(
                    path,
                    password,
                    PrivateKeyStorageFlags);
            }
            catch (CryptographicException promptException)
            {
                throw new InvalidOperationException(
                    $"The PFX/P12 certificate '{path}' could not be loaded with the supplied password.",
                    promptException);
            }
        }
        catch (CryptographicException exception)
        {
            throw new InvalidOperationException(
                $"The PFX/P12 certificate '{path}' could not be loaded with the configured password.",
                exception);
        }
    }

    private static X509Certificate2 LoadPemCertificate(
        string certificatePath,
        string? keyPath,
        string? suppliedPassword,
        Func<string, string?> passwordPrompt)
    {
        try
        {
            return X509Certificate2.CreateFromPemFile(certificatePath, keyPath);
        }
        catch (CryptographicException exception)
        {
            var password = suppliedPassword;
            if (string.IsNullOrEmpty(password))
            {
                var encryptedTextPath = keyPath ?? certificatePath;
                if (!IsEncryptedPem(encryptedTextPath))
                {
                    throw new InvalidOperationException(
                        $"The PEM certificate '{certificatePath}' could not be loaded with its private key.",
                        exception);
                }

                password = passwordPrompt("TLS private-key password: ");
                if (password == null)
                {
                    throw new InvalidOperationException(
                        $"The PEM private key '{encryptedTextPath}' is password protected. " +
                        "Supply COPILOT_PROXY_TLS_CERTIFICATE_PASSWORD or --tls-certificate-password in a non-interactive process.",
                        exception);
                }
            }

            try
            {
                return X509Certificate2.CreateFromEncryptedPemFile(certificatePath, password, keyPath);
            }
            catch (CryptographicException encryptedException)
            {
                throw new InvalidOperationException(
                    $"The PEM certificate '{certificatePath}' could not be loaded with the supplied password.",
                    encryptedException);
            }
        }
    }

    private static X509Certificate2 LoadCertificateFromStore(
        string thumbprint,
        StoreName storeName,
        StoreLocation storeLocation)
    {
        using var store = new X509Store(storeName, storeLocation);
        store.Open(OpenFlags.ReadOnly);
        var matches = store.Certificates.Find(
            X509FindType.FindByThumbprint,
            thumbprint,
            validOnly: false);
        if (matches.Count == 0)
        {
            throw new InvalidOperationException(
                $"No TLS certificate with thumbprint '{thumbprint}' was found in {storeLocation}/{storeName}.");
        }

        var certificate = matches[0];
        EnsureUsableCertificate(certificate, $"{storeLocation}/{storeName}/{thumbprint}");
        return certificate;
    }

    private static X509Certificate2? TryFindDevelopmentCertificate(
        string? host,
        IEnumerable<string> additionalNames,
        bool requireStandardDeveloperCertificate)
    {
        try
        {
            return FindDevelopmentCertificate(host, additionalNames, requireStandardDeveloperCertificate);
        }
        catch (Exception exception) when (
            exception is CryptographicException or
            UnauthorizedAccessException or
            PlatformNotSupportedException or
            System.Security.SecurityException or
            IOException)
        {
            return null;
        }
    }

    private static X509Certificate2? FindDevelopmentCertificate(
        string? host,
        IEnumerable<string> additionalNames,
        bool requireStandardDeveloperCertificate)
    {
        using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
        store.Open(OpenFlags.ReadOnly);
        return SelectDevelopmentCertificate(
            store.Certificates.Cast<X509Certificate2>(),
            host,
            additionalNames,
            requireStandardDeveloperCertificate);
    }

    internal static X509Certificate2? SelectDevelopmentCertificate(
        IEnumerable<X509Certificate2> certificates,
        string? host,
        IEnumerable<string> additionalNames,
        bool requireStandardDeveloperCertificate)
    {
        var now = DateTime.Now;
        var customNames = additionalNames.ToArray();
        var requiredNames = GetRequiredCertificateNames(host, customNames).ToList();
        if (requireStandardDeveloperCertificate &&
            !requiredNames.Contains("localhost", StringComparer.OrdinalIgnoreCase))
        {
            requiredNames.Add("localhost");
        }

        return certificates
            .Cast<X509Certificate2>()
            .Where(certificate =>
                certificate.HasPrivateKey &&
                certificate.NotBefore <= now &&
                certificate.NotAfter >= now &&
                certificate.Extensions
                    .Cast<X509Extension>()
                    .Any(extension => extension.Oid?.Value == DevelopmentCertificateOid) &&
                (!requireStandardDeveloperCertificate || !IsProxyGeneratedCertificate(certificate)) &&
                (customNames.Length == 0 || IsProxyGeneratedCertificate(certificate)) &&
                requiredNames.All(name => CertificateCoversName(certificate, name)))
            .OrderByDescending(certificate => !IsProxyGeneratedCertificate(certificate))
            .ThenByDescending(certificate => certificate.NotAfter)
            .FirstOrDefault();
    }

    private static bool TryPersistGeneratedCertificate(X509Certificate2 certificate)
    {
        try
        {
            using var storable = X509CertificateLoader.LoadPkcs12(
                certificate.Export(X509ContentType.Pkcs12),
                password: null,
                X509KeyStorageFlags.PersistKeySet | X509KeyStorageFlags.Exportable);
            using var store = new X509Store(StoreName.My, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            store.Add(storable);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (PlatformNotSupportedException)
        {
            return false;
        }
        catch (InvalidOperationException)
        {
            return false;
        }
        catch (System.Security.SecurityException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool IsProxyGeneratedCertificate(X509Certificate2 certificate)
    {
        return certificate.GetNameInfo(X509NameType.SimpleName, forIssuer: false)
            .Equals("Copilot Proxy", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyCollection<string> GetRequiredCertificateNames(
        string? host,
        IEnumerable<string> additionalNames)
    {
        var requiredNames = additionalNames
            .Select(name => name.Trim())
            .Where(name => name.Length > 0)
            .ToList();
        if (!string.IsNullOrWhiteSpace(host) &&
            !host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
            !host.Equals("0.0.0.0", StringComparison.Ordinal) &&
            !host.Equals("::", StringComparison.Ordinal) &&
            !host.Equals("*", StringComparison.Ordinal) &&
            !host.Equals("+", StringComparison.Ordinal))
        {
            requiredNames.Add(host.Trim('[', ']'));
        }

        return requiredNames
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool CertificateCoversName(X509Certificate2 certificate, string requiredName)
    {
        var extension = certificate.Extensions["2.5.29.17"] as X509SubjectAlternativeNameExtension;
        if (extension == null)
        {
            return false;
        }

        if (System.Net.IPAddress.TryParse(requiredName.Trim('[', ']'), out var requiredAddress))
        {
            return extension.EnumerateIPAddresses().Any(address => address.Equals(requiredAddress));
        }

        return extension.EnumerateDnsNames().Any(dnsName => DnsNameCovers(dnsName, requiredName));
    }

    private static bool DnsNameCovers(string pattern, string requiredName)
    {
        if (pattern.Equals(requiredName, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!pattern.StartsWith("*.", StringComparison.Ordinal))
        {
            return false;
        }

        var suffix = pattern[1..];
        if (!requiredName.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var labelLength = requiredName.Length - suffix.Length;
        return labelLength > 0 && !requiredName[..labelLength].Contains('.');
    }

    private static X509SubjectAlternativeNameExtension CreateSubjectAlternativeNames(
        string? host,
        IEnumerable<string>? additionalNames)
    {
        var builder = new SubjectAlternativeNameBuilder();
        builder.AddDnsName("localhost");
        builder.AddIpAddress(System.Net.IPAddress.Loopback);
        builder.AddIpAddress(System.Net.IPAddress.IPv6Loopback);

        if (!string.IsNullOrWhiteSpace(host) &&
            !host.Equals("localhost", StringComparison.OrdinalIgnoreCase) &&
            !host.Equals("0.0.0.0", StringComparison.Ordinal) &&
            !host.Equals("::", StringComparison.Ordinal) &&
            !host.Equals("*", StringComparison.Ordinal) &&
            !host.Equals("+", StringComparison.Ordinal))
        {
            if (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address))
            {
                if (!address.Equals(System.Net.IPAddress.Loopback) &&
                    !address.Equals(System.Net.IPAddress.IPv6Loopback))
                {
                    builder.AddIpAddress(address);
                }
            }
            else
            {
                builder.AddDnsName(host);
            }
        }

        foreach (var additionalName in additionalNames ?? [])
        {
            var normalized = additionalName?.Trim();
            if (string.IsNullOrWhiteSpace(normalized))
            {
                throw new InvalidOperationException("TLS certificate SAN values cannot be empty.");
            }

            if (System.Net.IPAddress.TryParse(normalized.Trim('[', ']'), out var address))
            {
                builder.AddIpAddress(address);
            }
            else
            {
                builder.AddDnsName(normalized);
            }
        }

        return new X509SubjectAlternativeNameExtension(builder.Build().RawData, critical: false);
    }

    private static (StoreName Name, StoreLocation Location) ParseStoreOptions(TlsOptions tls)
    {
        if (!Enum.TryParse<StoreName>(tls.CertificateStore, ignoreCase: true, out var storeName))
        {
            throw new InvalidOperationException(
                $"Unknown TLS certificate store '{tls.CertificateStore}'. Use a valid StoreName value such as My.");
        }

        if (!Enum.TryParse<StoreLocation>(tls.CertificateStoreLocation, ignoreCase: true, out var storeLocation))
        {
            throw new InvalidOperationException(
                $"Unknown TLS certificate store location '{tls.CertificateStoreLocation}'. Use CurrentUser or LocalMachine.");
        }

        return (storeName, storeLocation);
    }

    private static void EnsureUsableCertificate(X509Certificate2 certificate, string source)
    {
        if (!certificate.HasPrivateKey)
        {
            certificate.Dispose();
            throw new InvalidOperationException($"The TLS certificate '{source}' does not contain a private key.");
        }

        var now = DateTime.Now;
        if (certificate.NotBefore > now || certificate.NotAfter < now)
        {
            certificate.Dispose();
            throw new InvalidOperationException($"The TLS certificate '{source}' is not currently valid.");
        }
    }

    private static bool IsPemFile(string certificatePath, string? keyPath)
    {
        if (!string.IsNullOrEmpty(keyPath))
        {
            return true;
        }

        var extension = Path.GetExtension(certificatePath);
        if (extension.Equals(".pfx", StringComparison.OrdinalIgnoreCase) ||
            extension.Equals(".p12", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        using var reader = File.OpenText(certificatePath);
        return reader.ReadLine()?.Contains("-----BEGIN", StringComparison.Ordinal) == true;
    }

    private static bool IsEncryptedPem(string path)
    {
        var contents = File.ReadAllText(path);
        return contents.Contains("ENCRYPTED PRIVATE KEY", StringComparison.Ordinal) ||
            contents.Contains("Proc-Type: 4,ENCRYPTED", StringComparison.Ordinal);
    }

    private static string? NormalizeOptionalPath(string? path)
    {
        return string.IsNullOrWhiteSpace(path) ? null : PlatformPath.GetFullPath(path);
    }

    private static string? NormalizeThumbprint(string? thumbprint)
    {
        if (string.IsNullOrWhiteSpace(thumbprint))
        {
            return null;
        }

        return string.Concat(thumbprint.Where(character => !char.IsWhiteSpace(character) && character != '-'))
            .ToUpperInvariant();
    }

    private static X509KeyStorageFlags PrivateKeyStorageFlags =>
        X509KeyStorageFlags.Exportable |
        (OperatingSystem.IsMacOS() ? 0 : X509KeyStorageFlags.EphemeralKeySet);

    private const string DevelopmentCertificateOid = "1.3.6.1.4.1.311.84.1.1";
}
