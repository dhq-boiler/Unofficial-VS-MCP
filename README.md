# VS MCP Server

**Model Context Protocol (MCP) server for Visual Studio** — Enables AI agents like Claude Code to control Visual Studio features including debugging, building, editing, and UI automation.

> This is a **beta release**. Feedback and bug reports are welcome on [GitHub Issues](https://github.com/dhq-boiler/Unofficial-VS-MCP/issues).

> **100% AI Generated** — All code in this project was generated entirely by AI (Claude).

## Features

VS MCP Server exposes tools across the following categories:

| Category | Tools | Description |
|----------|------:|-------------|
| General | 7 | Execute VS commands, get IDE status, view tool help, toggle focus guard, audit foreground transitions |
| Solution & Project | 5 | Open/close solutions, list/inspect projects |
| Build | 6 | Build solution/project, clean, rebuild, get build errors, switch configuration |
| Editor | 7 | Open/close/read/write/edit files, find in files |
| Edit Preview | 4 | Diff preview, approve/reject edits with VS diff viewer |
| Code Navigation | 3 | Go to definition, find references, go to implementation |
| Solution Explorer | 6 | Add/remove projects, files, and references |
| Debugger | 21 | Start/stop/restart, attach, stepping, event waits, exception snapshots, watchdog, call stack, locals, threads, evaluate, run without debugging |
| Breakpoints | 4 | Set/remove/list, enable/disable breakpoints |
| Output & Diagnostics | 5 | Read/write/clear output panes, error list, XAML binding errors |
| Console | 3 | Read console output, send input/keys, get console info for debugged apps |
| UI Automation | 23 | Computer Use sessions, screenshots, UI trees, changes, element actions and guarded input |
| Web | 12 | Browser automation via Chrome CDP and Firefox RDP — navigation, DOM, console, network, screenshots |
| Test | 3 | Discover, run, and view test results |
| NuGet | 5 | Search, install, update, remove NuGet packages |
| Advanced Debug | 20 | Watch, thread/process management, immediate window, registers, memory, parallel stacks |

### Tool Details

#### General

| Tool | Description |
|------|-------------|
| `execute_command` | Execute a Visual Studio command by name |
| `get_status` | Get the current Visual Studio status including solution state, active document, and debugger mode |
| `get_help` | Get a categorized list of all available vs-mcp tools with descriptions |
| `focus_guard_get` | Get whether the focus guard is currently on |
| `focus_guard_set` | Control background behavior for the current VS instance. Physical input requires a separate opt-in. |
| `focus_guard_audit_read` | Inspect recent foreground transitions without collecting window titles |
| `focus_guard_audit_clear` | Clear the buffered foreground-transition events so a subsequent audit read starts from a clean slate |

#### Solution

| Tool | Description |
|------|-------------|
| `solution_open` | Open a solution or project file in Visual Studio |
| `solution_close` | Close the current solution |
| `solution_info` | Get information about the currently open solution |

#### Project

| Tool | Description |
|------|-------------|
| `project_list` | List all projects in the current solution |
| `project_info` | Get detailed information about a specific project |

#### Build

| Tool | Description |
|------|-------------|
| `build_solution` | Build the entire solution |
| `build_project` | Build a specific project |
| `clean` | Clean the solution build output |
| `rebuild` | Clean and rebuild the entire solution |
| `get_build_errors` | Get the list of build errors and warnings from the Visual Studio Error List |
| `build_configuration` | Get or set the active solution build configuration and platform (e.g. Debug/Release, Any CPU/x64) |

#### Editor

| Tool | Description |
|------|-------------|
| `file_open` | Open a file in the Visual Studio editor |
| `file_close` | Close a file in the editor |
| `file_read` | Read the contents of a file with optional line range |
| `file_write` | Write content to a file, replacing its entire contents |
| `file_edit` | Edit a file by replacing a specific text occurrence with new text |
| `get_active_document` | Get information about the currently active document in the editor |
| `find_in_files` | Search for text in files within the solution |

#### Edit Preview

| Tool | Description |
|------|-------------|
| `edit_preview` | Show a diff preview of proposed changes in VS and create a pending edit for approval |
| `edit_approve` | Approve a pending edit and apply the changes to the file |
| `edit_reject` | Reject a pending edit and discard the changes |
| `edit_list_pending` | List all pending edit previews with their status |

#### Code Navigation

| Tool | Description |
|------|-------------|
| `code_goto_definition` | Navigate to the definition of a symbol at the specified position |
| `code_find_references` | Find references in the Roslyn workspace without opening tabs. Set `showResults: true` for interactive VS search, including other languages. |
| `code_goto_implementation` | Navigate to the implementation of an interface or abstract member |

#### Solution Explorer

| Tool | Description |
|------|-------------|
| `solution_add_project` | Add an existing project to the current solution |
| `solution_remove_project` | Remove a project from the current solution |
| `project_add_file` | Add an existing file to a project |
| `project_remove_file` | Remove a file from a project |
| `project_add_reference` | Add a project-to-project reference |
| `project_remove_reference` | Remove a reference from a project |

#### Debugger

| Tool | Description |
|------|-------------|
| `debug_start` | Start debugging the startup project (equivalent to F5) |
| `debug_start_without_debugging` | Start the startup project without the debugger attached (equivalent to Ctrl+F5) |
| `debug_stop` | Stop debugging the current session |
| `debug_restart` | Restart debugging the current session |
| `debug_attach` | Attach the debugger to a running process by name or PID |
| `debug_break` | Break (pause) the debugger at the current execution point |
| `debug_continue` | Continue (resume) execution after a breakpoint or break |
| `debug_wait_for_event` | Wait for a debugger stop, a UI hang or session end without polling. The wait does not resume execution. |
| `debug_exception_snapshot` | Inspect an exception while execution is paused. Collect available exception details, stack frames and diagnostic context in one call. |
| `debug_step` | Step through code (direction: over, into, or out) |
| `debug_get_callstack` | Get the current call stack of the active thread |
| `debug_get_locals` | Get the local variables in the current stack frame |
| `debug_get_threads` | Get all threads in the current debug session |
| `debug_get_mode` | Get the current debugger mode (Design, Running, or Break) |
| `debug_evaluate` | Evaluate an expression in the current debug context (only works in break mode) |

Try the [order processing demo](samples/DebuggerEvents/README.md) to follow a bad input from a breakpoint to the exception it causes. After `debug_start`, call `debug_wait_for_event` with `{"events":["breakpoint"],"includeLocals":true}`. Resume with `debug_continue`, then wait for `{"events":["exception"]}`. The result already includes a snapshot. Use `debug_exception_snapshot` separately if Visual Studio is already paused on an exception and you need more detail.

Visual Studio must break on the exception. A matching current stop returns immediately. A timeout (`timeoutMs` from 0 to 60000, default 30000) leaves the debuggee alone. On a single stdio connection, send the command that starts or resumes execution **before** waiting. Snapshots may evaluate exception properties and include source code, variable values and debug output. Review them before sharing.

#### Debug Watchdog

When you launch a desktop app with `debug_start`, the watchdog checks whether its main window responds. It records sustained stalls even when the agent is busy with another tool. It never calls Break All, resumes the app or brings Visual Studio to the foreground to investigate.

| Tool | Description |
|------|-------------|
| `debug_watchdog_status` | Check whether the watchdog is monitoring a window before interpreting a quiet run. |
| `debug_watchdog_start` | Enable monitoring for a running debug session. |
| `debug_watchdog_stop` | Disable monitoring without stopping the app. |
| `debug_get_incidents` | Check for stalls after an operation, including stalls that have already cleared. |
| `debug_get_incident` | Inspect the evidence recorded for one incident. |
| `debug_diagnose_hang` | Collect diagnostic details, including available thread stacks when already paused. |

Try the [WPF watchdog demo](samples/DebugWatchdog/README.md). Trigger a scenario first, then call `debug_wait_for_event` with `{"events":["hang_detected"],"timeoutMs":15000}`. If the UI action itself timed out, check `debug_get_incidents` before retrying the action. A timeout alone does not establish that the action failed.

Treat an unresponsive window as a symptom. A busy loop and a thread waiting on a lock can both block the UI. Review the captured evidence before attributing a cause. Monitoring runs inside the extension. An idle AI client needs its own wake-up mechanism to act on a finding.

#### Breakpoint

| Tool | Description |
|------|-------------|
| `breakpoint_set` | Set a breakpoint (location, conditional, hit count, or function breakpoint) |
| `breakpoint_remove` | Remove a breakpoint at a specific file and line |
| `breakpoint_list` | List all breakpoints in the current solution |
| `breakpoint_enable` | Enable or disable a breakpoint at a specific file and line |

#### Output & Diagnostics

| Tool | Description |
|------|-------------|
| `output_write` | Write text to a Visual Studio Output window pane |
| `output_read` | Read the content of a Visual Studio Output window pane (supports regex pattern filtering) |
| `output_clear` | Clear the content of a Visual Studio Output window pane |
| `error_list_get` | Get all items from the Visual Studio Error List window |
| `diagnostics_binding_errors` | Extract XAML/WPF binding errors from the Debug output pane |

#### Console

| Tool | Description |
|------|-------------|
| `console_read` | Read the console output buffer of a debugged console application |
| `console_send` | Send text input or special keys to the console of a debugged console application |
| `console_get_info` | Get console buffer size, cursor position, and window information of a debugged console application |

#### Computer Use

Use the UI tool group for a running local desktop debuggee. For unattended testing while someone uses the PC, [launch Visual Studio on a separate desktop](scripts/isolated-vs.md) before starting the app. Connect to the returned MCP URL or start the proxy with `--pid` and the returned VS process ID. Opening a session does not move an existing app to another desktop.

In an isolated Exp instance, VS-MCP hides the XAML Live Preview pane to avoid stalls during WPF debugging. This can persist in the Exp window layout. The normal desktop is unaffected. Check `get_status.isolatedLivePreview` for the guard state. See the [comparison](docs/vs-responsiveness.md).

| Tool | Description |
|------|-------------|
| `computer_open` | Pin the main window and process. Choose `background` (default), `isolated`, or `interactive`. Pass the returned `sessionId` to subsequent tools. |
| `computer_observe` | Save a baseline of up to 150 UI Automation elements. Request `screenshot: true` for an optional image, limited to one per two seconds. Blank captures fall back to a labeled layout diagram. |
| `computer_act` | Use a unique `automationId` for `click`, `setValue`, `scroll`, `toggle` or `select`. Check the outcome before retrying. |
| `computer_wait` | Wait for a semantic change, or supply an `automationId` to wait for presence or disappearance (`absent: true`). |
| `computer_diff` | Read added, removed and changed elements since the last observation. A truncated tree cannot establish absence. |
| `computer_status` | Inspect the target, desktop isolation, foreground state and approval. |
| `computer_close` | Discard the session and permission. Debugging continues. Breaking or ending the debug session also releases the target. |

Background and isolated sessions use UI Automation only. The foreground app on the default desktop is protected from these actions. Application code can still open dialogs or activate windows. Separate desktops share hardware and application data. UI trees, images and diffs may contain private data.

Ask the user before choosing interactive mode. A physical `pointerClick`, `doubleClick`, `rightClick`, `drag` or navigation `key` on the default desktop needs approval in the VS notification bar. A pending request expires after two minutes. Once approved, the user has 30 seconds to return focus to the target and the client must submit the same action again. Each interactive session grants at most one physical action. Never repeat a rejected request. Coordinates are physical screen pixels, not coordinates from a resized image or layout diagram.

#### UI Automation

| Tool | Description |
|------|-------------|
| `ui_capture_window` | Capture a screenshot of the debugged application's main window (uses WGC for reliable capture even when occluded; works during debug break) |
| `ui_capture_region` | Capture a screenshot of a specific region of the debugged application's window |
| `ui_snapshot` | Capture a compact semantic snapshot (pruned UIA tree + screenshot + focus) in a single call; optimized for LLM-driven UI testing |
| `ui_get_tree` | Get the UI element tree of the debugged application's main window |
| `ui_find_elements` | Find UI elements matching specified criteria (supports `exact`/`contains`/`regex` match modes, `hasPattern` filter, and `ancestorAutomationId` scoping) |
| `ui_get_element` | Get detailed properties of a specific UI element by its AutomationId |
| `ui_click` | Click a UI element by AutomationId, Name, or screen coordinates |
| `ui_double_click` | Double-click a UI element by AutomationId, Name, or screen coordinates |
| `ui_right_click` | Right-click a UI element by AutomationId, Name, or screen coordinates |
| `ui_mouse_wheel` | Scroll using UI Automation or a message to the target window when possible |
| `ui_drag` | Perform a drag-and-drop operation from start coordinates to end coordinates |
| `ui_set_value` | Set the value of a UI element using ValuePattern |
| `ui_invoke` | Invoke the default action on a UI element using InvokePattern |
| `ui_send_keys` | With `automationId` and `text`, replace the complete value via UI Automation. Physical typing and shortcuts require `allowPhysicalInput: true` and an already focused debuggee. |
| `ui_wait_for_element` | Wait until a UI element reaches a given state (`appears`/`disappears`/`enabled`/`focused`) with a timeout |
| `ui_wait_idle` | Wait until the UI Automation tree stops changing for a quiet period (useful after triggering async UI updates) |

#### Watch

| Tool | Description |
|------|-------------|
| `watch_add` | Add a watch expression and return its current value (only works in break mode) |
| `watch_remove` | Remove a watch expression by value or index |
| `watch_list` | List all watch expressions with their current values |

#### Thread

| Tool | Description |
|------|-------------|
| `thread_switch` | Switch the active (current) thread by thread ID |
| `thread_set_frozen` | Freeze or thaw a thread |
| `thread_get_callstack` | Get the call stack of a specific thread by ID |

#### Process

| Tool | Description |
|------|-------------|
| `process_list_debugged` | List all processes currently being debugged |
| `process_list_local` | List local processes available for attaching the debugger |
| `process_detach` | Detach the debugger from a specific process |
| `process_terminate` | Terminate a process being debugged |

#### Immediate

| Tool | Description |
|------|-------------|
| `immediate_execute` | Execute an expression with side effects in the debugger context (like the Immediate Window) |

#### Module

| Tool | Description |
|------|-------------|
| `module_list` | List all loaded modules (DLLs/assemblies) in the current debug session |

#### Register

| Tool | Description |
|------|-------------|
| `register_list` | Get values of common CPU registers (works best in native or mixed-mode debugging) |
| `register_get` | Get the value of a specific CPU register by name |

#### Exception

| Tool | Description |
|------|-------------|
| `exception_settings_get` | Get exception break settings |
| `exception_settings_set` | Configure when to break on a specific exception type |

#### Memory

| Tool | Description |
|------|-------------|
| `memory_read` | Read memory bytes at an address expression or get a variable's memory representation |

#### Parallel

| Tool | Description |
|------|-------------|
| `parallel_stacks` | Get all threads' call stacks in a tree view, grouping threads that share common stack frames |
| `parallel_watch` | Evaluate the same expression on all threads and compare results |
| `parallel_tasks_list` | List TPL (Task Parallel Library) task information |

#### Web

| Tool | Description |
|------|-------------|
| `web_connect` | Connect to a browser for web debugging (Chrome/Edge via CDP, Firefox via RDP) |
| `web_disconnect` | Disconnect from the browser connection |
| `web_status` | Get the current browser connection status including console/network message counts |
| `web_navigate` | Navigate the browser to a URL |
| `web_screenshot` | Capture a screenshot of the current page |
| `web_dom_get` | Get the DOM tree of the current page with configurable depth |
| `web_dom_query` | Query DOM elements using a CSS selector |
| `web_console` | Manage browser console messages (enable/get/clear) |
| `web_js_execute` | Execute JavaScript in the browser page context |
| `web_network` | Manage network monitoring (enable/get/clear) |
| `web_element_click` | Click a DOM element found by CSS selector |
| `web_element_set_value` | Set the value of an input element found by CSS selector |

#### Test

| Tool | Description |
|------|-------------|
| `test_discover` | Discover all tests in the solution or a specific project |
| `test_run` | Run tests and get results with optional filtering by test name/category |
| `test_results` | Get detailed results from the last test run (or a specific TRX file) |

#### NuGet

| Tool | Description |
|------|-------------|
| `nuget_list` | List installed NuGet packages for a specific project |
| `nuget_search` | Search for NuGet packages on NuGet.org |
| `nuget_install` | Install a NuGet package into a project |
| `nuget_update` | Update a NuGet package to a specific version |
| `nuget_uninstall` | Remove a NuGet package from a project |

## Requirements

- **Visual Studio 2019** (16.0 or later), **Visual Studio 2022**, or **Visual Studio 2026** — Community, Professional, or Enterprise edition
- **Windows**
- **.NET Framework 4.8**
- **.NET 8.0 Runtime** (for the StdioProxy component)

## Installation

1. Install the extension from [Visual Studio Marketplace](https://marketplace.visualstudio.com/) or download the `.vsix` file from [Releases](https://github.com/dhq-boiler/Unofficial-VS-MCP/releases)
2. Restart Visual Studio
3. The MCP server starts automatically when Visual Studio launches

## Setup — Connecting with Claude Code

> **Note:** `%LOCALAPPDATA%` is not recognized in bash. You must specify the full absolute path (e.g. `C:\Users\<USERNAME>\AppData\Local\...`).

**Option A** — CLI command:

```
claude mcp add vs-mcp -- "C:\Users\<USERNAME>\AppData\Local\VsMcp\bin\VsMcp.StdioProxy.exe"
```

**Option B** — Manual configuration (add to your MCP config JSON):

```json
{
  "mcpServers": {
    "vs-mcp": {
      "command": "C:\\Users\\<USERNAME>\\AppData\\Local\\VsMcp\\bin\\VsMcp.StdioProxy.exe"
    }
  }
}
```

## Architecture

The extension runs an HTTP-based MCP server inside Visual Studio. A lightweight StdioProxy bridges stdio-based MCP clients (like Claude Code) to the HTTP server, enabling seamless communication.

```
Claude Code  ──stdio──▶  StdioProxy  ──HTTP──▶  VS Extension
                          (relay)                (MCP server)
```

When Visual Studio is not running, the StdioProxy provides offline responses for basic protocol operations and returns cached tool definitions.

## Multiple VS Instances

VS MCP Server supports multiple Visual Studio instances running simultaneously. Each VS instance registers itself via a port file (`%LOCALAPPDATA%\VsMcp\server.<PID>.port`) containing its HTTP port and the currently open solution path.

### Instance Selection

StdioProxy selects which VS instance to connect to based on command-line arguments:

| Argument | Behavior |
|----------|----------|
| *(none)* | Auto-detect — walks up from the current working directory to find `.sln` files and connects to the matching VS instance. Falls back to the most recently started VS instance if no `.sln` is found. |
| `--sln <path>` | Connects to the VS instance that has the specified solution open |
| `--pid <pid>` | Connects to the VS instance with the specified process ID |

### CWD-based Auto-Detection

When no `--sln` or `--pid` argument is provided, StdioProxy automatically discovers `.sln` files by walking up from the current working directory. This means that in most cases, **no explicit configuration is needed** — simply launching Claude Code from within a project directory is enough.

| Scenario | Behavior |
|----------|----------|
| 1 `.sln` found | Automatically connects to the VS instance with that solution |
| Multiple `.sln` found, 1 open in VS | Connects to the matching VS instance |
| Multiple `.sln` found, multiple open in VS | Connects to the closest match (nearest to CWD) and includes a hint in the `initialize` response |
| Multiple `.sln` found, none open in VS | Falls back to default behavior and includes a hint prompting the user to choose |
| No `.sln` found | Falls back to the most recently started VS instance |

### Configuration Examples

**Single instance** (auto-detect, no extra config needed):

```
claude mcp add vs-mcp -- "C:\Users\<USERNAME>\AppData\Local\VsMcp\bin\VsMcp.StdioProxy.exe"
```

**Multiple instances** (explicit solution-based — useful when CWD auto-detection is not sufficient):

```json
{
  "mcpServers": {
    "vs-mcp-frontend": {
      "command": "C:\\Users\\<USERNAME>\\AppData\\Local\\VsMcp\\bin\\VsMcp.StdioProxy.exe",
      "args": ["--sln", "C:\\Projects\\Frontend\\Frontend.sln"]
    },
    "vs-mcp-backend": {
      "command": "C:\\Users\\<USERNAME>\\AppData\\Local\\VsMcp\\bin\\VsMcp.StdioProxy.exe",
      "args": ["--sln", "C:\\Projects\\Backend\\Backend.sln"]
    }
  }
}
```

### Tool Filtering

Use the `--tools` argument to load only the tool categories you need. This reduces the number of tools exposed to the AI agent, which can improve token efficiency and response relevance.

| Preset | Categories |
|--------|------------|
| `core` | General, Solution, Project, Build, Editor, EditPreview, Output, Navigation, NuGet, SolutionExplorer, Test |
| `debug` | Debugger, Breakpoint, Watch, Thread, Process, Immediate, Module, Register, Exception, Memory, Parallel, Diagnostics, Console |
| `web` | Web |
| `ui` | UI |

**Examples:**

```
claude mcp add vs-mcp -- "C:\Users\<USERNAME>\AppData\Local\VsMcp\bin\VsMcp.StdioProxy.exe" --tools core,debug
```

```json
{
  "mcpServers": {
    "vs-mcp": {
      "command": "C:\\Users\\<USERNAME>\\AppData\\Local\\VsMcp\\bin\\VsMcp.StdioProxy.exe",
      "args": ["--tools", "core,debug"]
    }
  }
}
```

You can also specify individual category names (e.g. `--tools General,Build,Debugger`). Omitting `--tools` loads all tools.

### Reconnection

- If VS is restarted, StdioProxy automatically reconnects on the next `tools/call` request.
- Stale port files from crashed or closed VS instances are cleaned up automatically during discovery.

## Background operation

Build, clean, rebuild and configuration changes leave an active debug session running and return an error. Do not automatically stop someone else's debugging session to retry. Solution builds wait for a completion event without holding the UI thread. If completion is unconfirmed after 55 seconds, inspect Build output before retrying. The IDE may still be building.

Extension request tracing is off by default. For troubleshooting, set `VSMCP_TRACE=1` in the environment of a new Visual Studio process. Trace output in `%LOCALAPPDATA%\VsMcp\debug.log` may contain sensitive details. See the [responsiveness checks](docs/vs-responsiveness.md) for measured results and limits.

Use `ui_find_elements` to identify a control, `ui_invoke` for its default action
and `ui_set_value` to change text. If a control lacks the requested pattern,
report the limitation. Only request `allowPhysicalInput: true` during an
attended interaction with the target already in front. After a timeout, check
the application state before retrying. An action may already have reached it.
Older clients that pass `blockInput: true` must remove that option. The
extension keeps user input enabled.

The first targeted click or value replacement starts the bundled
`UiaWorker/VsMcp.UiaWorker.exe` on demand. The extension reuses it for the
same process and window. This covers `ui_invoke`, element-based `ui_click`,
`ui_set_value`, `ui_send_keys` with an AutomationId and text, and
`computer_act` click and setValue. The worker disables UI Automation's
automatic focus request. Applications can still move focus themselves.
Use a unique AutomationId. Name-based clicks also accept a single invokable
match among same-name nodes. Disabled and password controls are rejected.
A break, debug session end or target exit retires the worker. A lost reply
never triggers a second attempt or an automatic physical click.

Read an open document with `file_read` to see the editor contents. If a write
reports a conflict, preserve the user's unsaved edits and read the current
version before preparing another proposal. Do not close the tab to force a
reload.

The focus guard is on by default. Where the debugger supports it, the
extension requests suppression of foreground switching during MCP-driven
debugging. This is a best-effort request. Visual Studio, a
debuggee or another extension can still activate a window or show a dialog.
Explicit commands such as opening a file or previewing a diff can change the
selected tab. See the [audit and acceptance criteria](docs/background-operation-audit.md).

Auditing is off by default. To investigate foreground changes, call
`focus_guard_set` with `{"enabled":true,"auditEnabled":true}`, clear the
buffer with `focus_guard_audit_clear`, then call `focus_guard_audit_read`
after the test. Sampling at 100 ms can miss brief transitions. The audit
records whether this VS instance has focus and omits external window titles.
Disable sampling with `{"enabled":true,"auditEnabled":false}`.

### Earlier WPF example

Paired with **[jidodebugger](https://jidodebugger.dhq-boiler.dev/)**
— an upstream MCP server that sits above vs-mcp's desktop-app UIA
layer and supersedes it with WPF-native automation (bridge injection
into the debuggee, direct `ICommand` invocation, and
ViewModel-property waits via `wpf_bridge_inject` /
`wpf_invoke_command` / `wpf_wait_for`, on top of the raw UIA tools
vs-mcp already provides) — the loop becomes: vs-mcp launches the
debuggee under the focus guard, jidodebugger drives its UI over the
same MCP session. The following recording predates the current focus guard.

Recorded end-to-end run against a WPF debuggee (6 tool calls, zero
human interventions, zero foreground steals):

| # | Tool | Result | What the guard did |
|---|------|--------|--------------------|
| 1 | `debug_start` (vs-mcp) | Debugging started | VS restore *and* debuggee launch both stayed background — the user's foreground app was never activated |
| 2 | `wpf_bridge_inject` (jidodebugger) | payload attached | — |
| 3 | `wpf_invoke_command` LoadCommand (jidodebugger) | fired=true, awaitedAsync=true | — |
| 4 | `wpf_wait_for` viewModel appears (jidodebugger) | matchCount=5 (~3.9 s) | — |
| 5 | `wpf_invoke_command` OpenMemberByKeyCommand (jidodebugger) | fired=true, awaitedAsync=true | — |
| 6 | `wpf_wait_for` propertyNotNull (jidodebugger) | matched | — |

## Bundled Claude Code Skills

The VS Extension ships a small set of Claude Code skills that complement the MCP
tools. They are deployed automatically on extension startup to
`%USERPROFILE%\.claude\skills\`, so Claude Code picks them up without manual setup.

| Skill | Purpose |
|-------|---------|
| `vs-ui-explore` | Autonomous UI crawl of a VS debuggee — drives the app via `ui_snapshot`, `ui_find_elements`, and the `ui_wait_*` primitives, then reports crashes, error dialogs, unreachable screens, and disabled-but-expected states. Trigger it with prompts like "crawl the UI and report bugs". |

Source files live under `src/VsMcp.Extension/Skills/`; edit them there and the
extension will redeploy the updated copy on next launch (it compares file
content and skips unchanged files).

## Contributing

**Pull Requests are not accepted.**

For feature requests and bug reports, please use [GitHub Issues](https://github.com/dhq-boiler/Unofficial-VS-MCP/issues).

## License

[MIT License](LICENSE.txt)
