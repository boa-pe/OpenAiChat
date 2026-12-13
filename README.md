# OpenAI Compatible Chat (WinForms)

A Windows desktop chat client for any OpenAI-compatible API server
(OpenAI, LM Studio, llama.cpp server, Ollama, vLLM, LocalAI, etc.), with
image/file attachments, Markdown rendering and sandboxed agent tools.

<p align="center"><img src="Assets/app.png" alt="OpenAiChat icon" width="96"></p>

## Features

- **Server setting (ip:port)**: enter e.g. `192.168.1.50:1234` (scheme optional).
  It is saved to `%AppData%\OpenAiChat\settings.json` and restored on next launch.
- **Auto-connect and empty chat**: on startup the app connects to the saved server,
  loads the model list and starts a fresh chat. A background health check keeps
  the connection status dot (●) up to date.
- **Markdown rendering**: assistant replies are rendered as Markdown (headings,
  lists, tables, inline formatting) with syntax-highlighted code blocks.
- **Copy-paste attachments (Ctrl+V)**: paste anything from the clipboard
  directly into the chat:
  - **Screenshots / copied images** (Snipping Tool, browser "Copy image",
    Paint) are saved as temporary PNG files and attached as images.
  - **Copied files** (Ctrl+C in Explorer) are attached from their location.
  - Plain-text paste works as usual.
- **Drag and drop attachments**: drop images or files anywhere on the window
  or onto the input box.
- **Image attachments (vision)**: PNG/JPG/GIF/WEBP images are sent as
  `image_url` content parts (base64 data URI) to vision-capable models.
- **File attachments**: text/code files (multi-select supported) are inlined
  into the message. Binary files are noted locally.
- **Working folder indexing**: the configured working folder is scanned
  recursively (depth/count limited) and its contents are injected into every
  request as a system prompt, so the model knows which files already exist.
  The index is rebuilt when files are created or the working folder changes.
- **Agent tools** (OpenAI function calling):
  - `list_directory`: explore a subfolder (files, sizes, dates).
  - `read_file`: read an existing text file (binary files and files over
    512 KB are refused).
  - `write_file`: create or overwrite a file. A preview dialog asks you to
    **Create / Reject** (with an opt-in "always allow").
  - `fetch_web_page`: fetch a public http(s) URL and return its text
    (HTML stripped, size and time limited). Requests to local or private
    network addresses are refused, including after DNS resolution and redirects.
- **Permission settings** (⚙): file access and web access can each be set to
  *Ask*, *Allow* or *Deny*.
- **Metrics monitor**: a compact card next to the prompt input shows the
  context-window fill (ring gauge), generation speed, system RAM, GPU VRAM and
  GPU temperature/load. Hover for the full breakdown (cached / prompt / answer
  tokens, prompt and generation tok/s). Token counts come from the server's
  `usage` / llama.cpp `timings`. The context size is read from llama.cpp
  `/props`, LM Studio, vLLM or Ollama. RAM and GPU values are sampled locally
  (GPU via NVIDIA NVML, hidden without an NVIDIA driver).
- **Themes**: follows the Windows light/dark mode live, or can be forced to
  Light or Dark in Settings.
- **Model list refresh (⟳)** and **New chat (✕)** buttons.
- Temporary files from pasted images are cleaned up when the app closes.

## Requirements

- Windows 10/11 x64
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) to build
- Any OpenAI-compatible server. Tool calling and vision support depend on the
  model and server you connect to.

## Getting started

```powershell
git clone <repository-url> OpenAiChat
cd OpenAiChat
dotnet run
```

On first launch, enter your server address (e.g. `127.0.0.1:1234` for
LM Studio), pick a model, and optionally set a working folder in Settings (⚙).

## Release build (single binary)

The project is configured for single-file publishing to `win-x64`.

### Option 1: publish script (recommended)

Run from the repository root:

```powershell
.\publish.ps1                 # framework-dependent: small exe, requires the .NET 10 Desktop Runtime
.\publish.ps1 -SelfContained  # self-contained: larger exe (bundles the runtime, compressed), runs on any Windows x64
.\publish.ps1 -Zip            # also creates OpenAiChat-win-x64.zip
```

The output is a single `publish\OpenAiChat.exe`. The script clears that
folder before every run.

### Option 2: plain dotnet CLI

```powershell
# Framework-dependent single file (needs the .NET 10 Desktop Runtime on the target machine)
dotnet publish -c Release -o publish

# Self-contained single file (no runtime needed on the target machine)
dotnet publish -c Release -r win-x64 --self-contained true -o publish
```

Without `-o`, the output goes to
`bin\Release\net10.0-windows\win-x64\publish\`. The publish settings
(`PublishSingleFile`, compression for self-contained builds, embedded debug
symbols) are set in `OpenAiChat.csproj`, so no other flags are needed.

### Distribution notes

- **Framework-dependent** builds require the
  [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)
  on the target machine.
- **Self-contained** builds include the runtime: copy just `OpenAiChat.exe`.
- To avoid SmartScreen warnings, sign the exe with a code-signing certificate
  before distribution.

## Notes and limitations

- Agent tools require a server/model that supports tool calling
  (`/v1/chat/completions` with `tools`). Models without tool support simply
  won't use them.
- Reading and listing are restricted to the configured working folder.
  Writing may target any path, but writes outside the working folder always
  show the confirmation dialog, even when file access is set to *Allow*.
- Images require a vision-capable model.
- Settings are stored per user in `%AppData%\OpenAiChat\settings.json`,
  never in the repository.

## Project layout

| Path | Purpose |
|---|---|
| `Program.cs` | Entry point |
| `MainForm.cs` | Main window: UI, chat loop, attachments, settings dialog, tool execution |
| `ChatPanel.cs` | Chat view: rounded message bubbles, typing indicator, custom scrollbar |
| `Markdown.cs` | Markdown parser, syntax highlighter and layout engine for message rendering |
| `OpenAiClient.cs` | HTTP client for `/v1/models` and streaming `/v1/chat/completions`, tool definitions |
| `MetricsMonitor.cs` | Metrics card next to the input (context ring, speed/RAM/VRAM/GPU bars) |
| `SystemMetrics.cs` | Local RAM (Win32) and NVIDIA GPU (NVML) sampling |
| `FolderIndex.cs` | Recursive working-folder scan rendered into the system prompt |
| `AppSettings.cs` | JSON settings persistence |
| `Theme.cs` | Colors, fonts, system light/dark detection, rounded button |
| `ThemedComboBox.cs` | Custom-drawn dropdown (model picker) that survives live theme switches |
| `ThemedInputBox.cs` | Multiline input with the themed scrollbar |
| `Assets/` | Application icon (`app.ico`, `app.png`) |
| `publish.ps1` | One-command release build script |
