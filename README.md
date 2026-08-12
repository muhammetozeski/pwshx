# pwshx

![.NET Version](https://img.shields.io/badge/.NET-10.0-blue)
![Platform](https://img.shields.io/badge/Platform-Windows%20x64-lightgrey)
![License](https://img.shields.io/badge/License-MIT-green)

`pwshx` is a command-line wrapper utility designed to execute PowerShell commands on the host operating system while completely detaching them from the calling process tree. It serves as an execution proxy that bypasses standard quoting issues and prevents blocking the parent process when launching GUI or persistent applications.

## Description

This tool was specifically created so that AI agents (like Antigravity) that are forced to work inside a sandbox can break out of the sandbox and execute operations directly on the host machine.

It resolves common constraints encountered when AI agents attempt to run complex commands or GUI applications on a Windows host system. By capturing the raw `Environment.CommandLine` directly and encoding the payload in Base64, `pwshx` avoids the "escaping hell" associated with nested quotation marks. It leverages the Windows Management Instrumentation (WMI) `Win32_Process` class to launch the final payload, ensuring the newly created process is entirely disconnected from the parent process tree, preventing deadlock scenarios.

## Features

- **Raw Argument Extraction**: Bypasses standard argument parsing to preserve the exact formatting and quotation marks of the provided command.
- **Base64 Payload Encoding**: Ensures 100% integrity of complex strings and special characters during transmission to the payload handler.
- **WMI Process Detachment**: Launches processes completely detached from the caller's process tree via `Win32_Process`.
- **Non-blocking Execution**: Ideal for starting persistent GUI applications without hanging the calling terminal or script.
- **UTF-8 Support**: Forces UTF-8 encoding in the target PowerShell session for complete unicode compatibility.

## Security Architecture

- **Sandbox Breakout Mechanism**: `pwshx` uses named pipes (`NamedPipeServerStreamAcl`) to facilitate communication between the initial wrapper and the execution payload, requiring no external files.
- **Process Isolation**: The payload is executed via WMI, meaning it does not inherit handles, standard input/output streams, or the process hierarchy of the caller. This provides a clean execution environment.

## Build and Installation Steps

### Prerequisites
- .NET 10.0 SDK
- Windows Operating System (x64)

### Building from Source

1. Clone the repository.
2. Navigate to the project directory.
3. Build the portable executable:
```powershell
dotnet publish -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o .\publish\portable
```
4. Build the framework-dependent executable:
```powershell
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o .\publish\framework-dependent
```

### Installation

For standalone use, download the portable release from the GitHub Releases page and place it in any directory that is included in your system's `PATH` environment variable.

## Usage

Prefix your PowerShell commands with `pwshx`. For complex commands containing quotes, use a Here-String block:

```powershell
pwshx @'
Write-Output "This is a complex command with 'single' and ""double"" quotes."
Start-Process "notepad.exe"
'@
```
