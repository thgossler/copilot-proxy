@echo off
rem Starts Claude Code against Copilot Proxy, using any model available through GitHub Copilot
rem (Claude, GPT, Gemini, ...), with the current directory as workspace.
rem
rem Usage: scripts\clients\claude-code-cli.cmd [model] [claude arguments...]
rem   scripts\clients\claude-code-cli.cmd claude-sonnet-5
rem   scripts\clients\claude-code-cli.cmd gpt-5.3-codex
rem   set CLAUDE_FAST_MODEL=gpt-6-luna
rem   scripts\clients\claude-code-cli.cmd gpt-6.2-sol -p "Explain this repo"
rem
rem Arguments: [model] is optional; when omitted, the script displays a numbered model picker.
rem Any remaining arguments are passed unchanged to Claude Code.
rem State is written below scripts\clients\.agents\claude, leaving %%USERPROFILE%%\.claude untouched.
rem CLAUDE_FAST_MODEL selects the model used for background tasks.
setlocal
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0helpers\copilot-proxy-client.ps1" claude %*
exit /b %ERRORLEVEL%
