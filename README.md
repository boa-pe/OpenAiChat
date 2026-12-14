# OpenAI Compatible Chat (WinForms)

A Windows desktop chat client for any OpenAI-compatible API server
(OpenAI, LM Studio, llama.cpp server, Ollama, vLLM, LocalAI, etc.), with
image/file attachments, Markdown rendering and sandboxed agent tools.

<p align="center"><img src="Assets/app.png" alt="OpenAiChat icon" width="96"></p>

## Features

- **Server setting (ip:port)**: enter e.g. `192.168.1.50:1234` (scheme optional).
  It is saved to `~/.openaichat/settings.json` and restored on next launch.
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
  - `write_file`: create or overwrite a file (the confirmation dialog shows a
    preview of the content).
  - `fetch_web_page`: fetch a public http(s) URL and return its text
    (HTML stripped, size and time limited). Requests to local or private
    network addresses are refused, including after DNS resolution and redirects.
  - `run_command`: run a command line with `cmd.exe` in the working folder (or
    a subfolder) and return its exit code and output. It runs without a
    window and with stdin closed, and is killed after its time limit
    (default 120 s, max 600 s) or when you press Stop. The confirmation
    dialog shows the full command.
- **Tool permissions**: every tool call asks first, with **Allow once**,
  **Always allow**, **Always deny** or **Reject**. Your choices are stored in
  `~/.openaichat/tool-permissions.json`
  (`{ "AlwaysAllow": ["read_file"], "AlwaysDeny": ["fetch_web_page"] }`):
  always-allowed tools run without asking, always-denied tools are refused
  without asking (a tool listed in both is denied). Settings (⚙) shows both
  lists: **Add…** puts a tool (for `run_command`, a program such as `git`) on
  a list, moving it from the other list if needed; double-click an entry
  (or press Enter / F2) to edit it; select entries and press **Remove** (or
  Delete) to put a tool back to asking every time. You can also edit the file directly. Writes outside
  the working folder always ask, even when `write_file` is always allowed.
- **Per-folder permissions**: when the working folder contains
  `.openaichat\tool-permissions.json`, that file is used instead of the global
  one while the folder is the working folder (checked at startup and when the
  working folder changes); "Always allow / deny" choices and Settings edits are
  saved to it. Settings shows which file is active.
  - If the file allows anything, the app first asks whether to trust it and
    lists what it allows. The answer is remembered for exactly that content
    (SHA-256 in `~/.openaichat/trusted-permissions.json`); if the file changes
    outside the app, you are asked again. A file that only denies is used
    without asking. Declined, unreadable or broken files fall back to the
    global permissions.
  - Writes into a `.openaichat` folder (the working folder's or the global one)
    always ask, so the model cannot quietly grant itself permissions.
  - Relative paths in rules (`read_file:secret`) are resolved against the
    working folder, so a project file keeps working when the folder moves.
- **Path and domain rules**: file and web entries can be limited to a path
  or a domain, written `tool:argument`:
  - `read_file:C:\Projects\app` covers that folder and everything in it
    (whole folder names: it does not cover `C:\Projects\apple`); a file path
    covers just that file. The same works for `list_directory` and
    `write_file`. Without a path (`read_file`) an entry covers the **working
    folder** (and everything in it), not every path: a denied `write_file`
    refuses writes in the working folder, while writes elsewhere still ask.
  - `fetch_web_page:example.com` covers that site and its subdomains
    (`docs.example.com`, not `badexample.com`). Redirects are followed one
    hop at a time and every host is checked: a redirect to a denied site is
    refused, and a fetch allowed only by a domain rule does not follow a
    redirect to a site that rule does not cover.
  - **Wildcard `*`**, only as the last part of a rule:
    `read_file:*` = any path, `fetch_web_page:*` = any site,
    `run_command:*` = any command; `read_file:D:\aaa\*` = everything inside
    `D:\aaa` (not the folder itself); `run_command:git *` = any git command
    (same as `run_command:git`). A `*` anywhere else is rejected. For file
    rules, `*` is the least specific rule, so any folder rule overrides it.
  - **File rules: the most specific rule wins** (the deepest folder, or the
    file itself; deny if an allow and a deny name the same path). Deny
    `read_file:D:\aaa` and allow `read_file:D:\aaa\test`: files in
    `D:\aaa\test` can be read, the rest of `D:\aaa` cannot. Or the other way
    round: allow `read_file` and deny `read_file:C:\work\secret` to block one
    subfolder. A rule without a path counts as a rule for the working folder.
  - **Web rules: deny wins**: a denied domain is refused even when a broader
    or narrower domain is allowed.
  - The confirmation dialog's "applies to" list offers the working folder
    (when the path is inside it), the folder or the file (for web: any site,
    the domain or the exact host). In Settings,
    **Add…** has a Path field (with Browse…; relative paths are resolved
    inside the working folder) or a Domain field.
  - Rules do not widen the sandbox: `list_directory` and `read_file` still
    only reach the working folder. Writes outside it always ask unless an
    explicit `write_file:<path>` rule covers them (plain `write_file` only
    covers the working folder).
- **Command permissions are command prefixes**: for `run_command`, a rule is
  the start of a command, matched word by word (case-insensitive, `GIT.EXE`
  = `git`): `run_command:git` covers every git command, `run_command:git log`
  covers `git log --oneline` but not `git rm` or `git logx`.
  - When a command asks, the dialog has an "applies to" list to choose what
    *Always allow* / *Always deny* save: the program (`git`), program plus
    first argument (`git log`, the default for subcommands) or the whole
    command. In Settings, **Add…** takes the same kind of prefix.
  - **Deny wins over allow**: with `git` allowed and `git rm` denied,
    `git log` runs without asking and `git rm` is refused.
  - An allow rule runs a command without asking only when it is a simple
    command: one program, no `&`, `|`, `<`, `>`, `^`, `( )`, `%var%` or
    `!var!`. Harmless redirections are allowed: merging streams (`2>&1`) and
    discarding output (`>nul`, `2>nul`). Anything else always asks.
  - A deny rule matching any command in a chained line refuses the whole
    line. `run_command` on its own in the deny list disables the tool.
  - Deny rules are best effort, because they match the start of the command
    only: `git push --force` does not catch `git push origin --force`, and a
    denied command can still be started indirectly (a script, `cmd /c`).
    Never always-allow `cmd`, `powershell` or similar: that allows any command.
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
  show the confirmation dialog, even when `write_file` is always allowed.
- Images require a vision-capable model.
- Settings are stored per user in `~/.openaichat/` (that is
  `%USERPROFILE%\.openaichat\`): `settings.json`, `tool-permissions.json` and
  `trusted-permissions.json`. A working folder may have its own
  `.openaichat\tool-permissions.json` (see above). Settings are
  never in the repository. On first start, files from the old location
  `%AppData%\OpenAiChat\` are copied there (the old files are left as they are).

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
| `AppPaths.cs` | Config folder `~/.openaichat` and migration from `%AppData%\OpenAiChat` |
| `AccessRules.cs` | Path and domain rules for the file and web tools |
| `AddToolPermissionDialog.cs` | Settings dialog for adding an entry to the allow / deny list |
| `AppSettings.cs` | JSON settings persistence |
| `CommandRunner.cs` | `run_command`: cmd.exe execution and per-program parsing |
| `ToolPermissions.cs` | Always-allowed / always-denied tools, persisted in `tool-permissions.json` |
| `Theme.cs` | Colors, fonts, system light/dark detection, rounded button |
| `ProjectTrust.cs` | Remembers trusted per-folder permission files (by content hash) |
| `ThemedComboBox.cs` | Custom-drawn dropdown (model picker) that survives live theme switches |
| `ThemedListBox.cs` | Themed list (owner-drawn items, dark scrollbars) used for the permission lists in Settings |
| `ThemedInputBox.cs` | Multiline input with the themed scrollbar |
| `Assets/` | Application icon (`app.ico`, `app.png`) |
| `publish.ps1` | One-command release build script |
