# Usage

This guide covers operating WinDbg Copilot Chat. See the [README](../README.md) for installation and [Design](design.md) for implementation rationale.

## Authentication

Opening the chat pane makes one connection attempt with saved authentication. If no usable login exists, open the GitHub account menu and select **Sign in**. When authenticated, the same menu offers **Switch account**. A failed connection leaves **Connect** available for retry and does not repeatedly launch authentication.

Sign-in uses an installed official GitHub Copilot CLI. The SDK's bundled runtime is not an interactive CLI. If the official CLI is missing, the extension can offer a confirmed per-user installation through WinGet. Managed devices can use an organization-approved installation instead. Restart WinDbg if a newly installed CLI is not yet discoverable.

Authentication runs in a visible PowerShell console using the CLI's device-code flow. Follow the instructions in that window and use **Use a different account** on GitHub's account-selection page when switching accounts. Closing only the browser does not cancel the CLI; close or cancel the console to abort. A clipboard-copy warning does not by itself mean authentication failed.

The extension keeps its Copilot home under `%LOCALAPPDATA%\WinDbgCopilotChat\runtime`. Device codes and tokens do not cross the JavaScript bridge. The in-process SDK uses standard authentication precedence, including inherited `COPILOT_GITHUB_TOKEN`, `GH_TOKEN`, and `GITHUB_TOKEN` overrides. These can take precedence over the CLI-selected account; to use CLI account switching, remove the overrides before starting WinDbg. The extension does not clear or change these token variables. Do not paste tokens into chat.

The native Copilot runtime now runs inside WinDbg. Restart WinDbg after updating the extension; reconnecting chat cannot replace an already-loaded native runtime. The extension sets `COPILOT_CLI_PATH` only within the WinDbg process to find its bundled runtime. An existing override to a different runtime produces an explicit connection error; remove that override and restart WinDbg. No user or system environment setting is written.

Switching accounts starts a fresh Ask session but retains local history. The history directory is shared by accounts on the same Windows profile, so account switching is not a history-isolation boundary. The extension does not provide credential deletion.

## Logging

Extension, chat runtime, and Copilot SDK logs are routed to WinDbg diagnostics. The default minimum level is `Information`. Set `WINDBG_COPILOT_LOG_LEVEL` before starting WinDbg to `Trace`, `Debug`, `Information`, `Warning`, `Error`, `Critical`, or `None`, then restart WinDbg.

Use `Debug` when troubleshooting MCP. It records configuration sources, server and tool counts, status transitions, reconnects, refresh scheduling, and session recreation or resumption. It does not record MCP commands, environment values, headers, credentials, authorization URLs, tool arguments, or tool results.

## Chats and sessions

The header provides account, history, session-title, and new-chat controls. Rename a session with the pencil icon. Generated titles are used when available; a manual name takes precedence. New chat resets session usage and starts in **Manual permissions** mode. It prefers the effective organization/device default model supplied by the SDK, otherwise retaining the selected model or using Auto.

The history panel can search, rename, resume, and delete saved sessions. To delete the current session, first open another session or create a new chat. Resuming never reruns old commands or reattaches an old debugger target. Treat old results as historical evidence, not facts about the currently loaded target.

UI history is stored under `%LOCALAPPDATA%\WinDbgCopilotChat\runtime\chat-history`. It can include conversation text, attached image data, local tool output, and output withheld from Copilot. It is not additionally encrypted. A history record is limited to 64 MiB; failed saves are reported rather than silently trimmed. Uninstalling retains local history and credentials.

The session information panel shows SDK-reported model, context usage, and cost. Values can be missing or partial and are not an account billing statement. Compaction costs are not included.

## Responses, links, and speech

Completed responses expose copy, browser-report, Immersive Reader, and read/stop controls. Browser reports are served only on `127.0.0.1` at random URLs, remain in memory for up to one hour, and are cleared when WinDbg exits. The URL can expose sensitive chat content while it remains live.

HTTP and HTTPS links open in the default browser only when clicked. Links using `windbg-command:` execute the displayed command directly against the current stopped target. The click is the authorization: there is no additional chat confirmation, and output remains in WinDbg rather than being added to AI context. Review command links before using them.

Read aloud never autoplays. It uses voices exposed by WebView2; a voice reported as non-local may send text to the operating-system voice provider.

## Models and attachments

Changing the model affects the current session's next message while preserving its history, ID, and approval mode. It can reset the prompt cache and increase cost. Model availability, prices, limits, and image support are SDK-reported and account-policy dependent.

Each new chat, including the initial connection, resolves managed settings for the current SDK account. An organization default is used when provided, with device policy taking precedence according to SDK rules; VS Code-only defaults are not read. A managed reasoning-effort default accompanies its managed model. If no managed model is configured, the existing explicit/previous selection and that model's default effort are used, falling back to Auto when no selection exists. History resume and MCP reconnect do not replace the saved selection with an overridable organization default. Locked managed model controls remain authoritative and conflicting changes fail explicitly. The displayed and saved selection comes from the SDK's actual session model.

The model menu shows **Org default** beside the effective organization-provided default, independently of the current selection checkmark. Hovering the badge explains that it is the default for new chats. The badge uses the SDK's server-source provenance from the most recent successful new-chat settings resolution; device, policy-helper, unknown-source and absent defaults are not labeled as organization defaults. Selecting another model or reopening history does not move the badge.

Managed-settings resolution errors, unresolved policy and returned diagnostics stop new-chat creation with an error instead of silently falling back or replacing the current conversation. This includes SDK warnings about serving retained settings after a failed refresh. The SDK's normal account policy cache is used; creating a chat does not force a network refresh.

For models that advertise reasoning levels, the **Reasoning effort** selector appears next to the model picker. It affects subsequent requests, is saved with the conversation, and is restored when that conversation is reopened. New chats use the managed effort when supplied with a managed model, otherwise the selected model's default. Explicit model changes return to that model's default, subject to locked policy. Model and effort changes are unavailable during a response.

Use the paperclip, drag and drop, or paste files into the composer. Selecting a file does not send it; **Send** submits the message and remaining attachments.

- Supported text: UTF-8 or BOM-marked UTF-16 logs, source, and text files.
- Supported images: PNG, JPEG, GIF, and WebP.
- Limits: 5 files, 8 MiB combined, 256 KiB per text file, and 4 MiB per image.
- Unsupported: PDF, Office documents, archives, executables, and dump files.

Text is submitted as explicitly labeled untrusted file data. Images use inline base64 data and are retained in UI history for previews. No temporary files or arbitrary local paths are passed through the web bridge.

## Tools and MCP servers

The wrench in the composer opens the tool picker. Only `debugger_command` and `debugger_target` are selected initially. Additional SDK built-ins and explicitly configured MCP tools are opt-in. Selection is shared across this extension's chats and saved in `%LOCALAPPDATA%\WinDbgCopilotChat\tools.json`.

The footer's **Permissions** menu uses the Visual Studio Code names: **Manual permissions**, **Assisted permissions**, and **Allow all**. Open it with a click or the arrow keys, navigate with Up/Down or Home/End, select with Enter/Space, and dismiss with Escape, Tab or an outside click. Escape returns focus to the trigger. A requested mode is not displayed as active until the SDK confirms it. These names do not imply that VS Code settings or approval rules are shared with this extension.

All selected tool executions use the SDK permission pipeline, without an extra extension-side execution prompt. **Manual permissions** asks when the SDK requires approval; applicable SDK approval rules can avoid a prompt. `debugger_target` remains an automatic metadata-only query. `debugger_command` results are displayed locally, and Manual permissions requires separate output-sharing approval. Other enabled tools return approved results directly to Copilot. **Allow all** authorizes eligible execution and sharing until changed, except mandatory managed-policy requests and output from Assisted debugger executions. Permission cards show purpose, command, paths, URL or MCP tool when available, with the original SDK request under **Full permission request**.

**Assisted permissions** uses the SDK's model-based safety review for eligible selected tools. A usable approval recommendation can authorize execution; missing, failed, excluded or non-approving reviews fall back to your approval. Mandatory human approval and sandbox-bypass requests are not automatically accepted by the host. Review explanations are shown when manual confirmation is needed. The SDK's authoritative mode is displayed if a managed policy prevents a requested change. New and reopened chats start in **Manual permissions**; MCP reconnection retains the current mode.

The review receives current debugger metadata: live, dump, replay or unknown mode, target kind, execution state and stopped-target availability. This is advisory context, not a safety guarantee or sandbox: dump commands can still affect the debugger host. Unknown debugger modes require your execution approval. A changed target snapshot blocks an already reviewed command and requires a fresh request; target identity changes with identical metadata cannot be reliably detected.

In Assisted permissions, `debugger_command` output is displayed locally and **always requires separate sharing approval**, even if you switch to **Allow all** before responding. Denying sharing cannot undo execution. Other tools still return approved results directly. Safety reviews can incur additional model usage/AI credits; the SDK chooses the review model according to provider and policy.

Enable the built-in `ask_user` tool in the picker to let Copilot ask structured questions. Enabled MCP tools can also request input. Forms support text, single- and multi-select choices, booleans and numbers, including defaults and supported bounds. **Send answers** shares the values with Copilot or the requesting tool; **Decline** and **Cancel** return distinct responses without answers. **Allow all** never answers questions automatically. Questions use SDK permissions without an extra host execution prompt. Cancelling the response or leaving the conversation cancels pending forms. Forms are not restored from local UI history; do not enter passwords or secrets.

Forms are limited to 32 fields and 100,000 serialized characters for the request or answer, with at most 32,000 UTF-16 code units per text answer. Nested objects, arbitrary arrays, patterns, format constraints, and URL-based questions are not supported: the extension displays a cancellation reason instead of weakening the schema or opening a URL. An unsupported question may require continuing the conversation with a plain-text answer instead.

Use **Open mcp.json** to edit the active configuration, then **Reload tools**. The extension checks `%LOCALAPPDATA%\WinDbgCopilotChat\mcp.json` first and `%APPDATA%\Code\User\mcp.json` second unless a choice was previously saved. Missing files are created with an empty `servers` object; existing files are never overwritten. Opening a file does not reload it or connect servers.

Both VS Code's `servers` object and the SDK's `mcpServers` object are accepted. JSON comments and trailing commas are supported. Available transports are `stdio` (`local` is an alias) and `http`:

```json
{
	"servers": {
		"local-tools": {
			"type": "stdio",
			"command": "node",
			"args": ["C:/tools/example-mcp/server.js"]
		},
		"remote-tools": {
			"type": "http",
			"url": "https://example.com/mcp",
			"headers": { "Authorization": "Bearer ${env:EXAMPLE_MCP_TOKEN}" }
		}
	}
}
```

Stdio servers accept `command`, `args`, `env`, and `cwd`/`workingDirectory`; HTTP servers accept `url` and `headers`. Both accept `tools` and a positive `timeout`. `${env:NAME}` and `${userHome}` are resolved in the native process. VS Code inputs, workspace/configuration variables, secret storage, `envFile`, and legacy SSE are not supported.

Enable each server and confirm the native trust prompt before selecting its tools. Starting a server can run code or contact a service before a tool call occurs. Only load configurations you trust. Environment changes require restarting WinDbg.

For OAuth-capable HTTP servers, enable the connection and use **Sign in**. The SDK owns browser authorization, callback handling, and persistent OS-keychain token storage. Tokens and authorization URLs are not sent to the web bridge or stored in `mcp.json`. Disconnecting does not revoke credentials. **Sign in again** clears the SDK's cached token for that server after confirmation, but does not clear browser cookies or configured authorization headers.

## Safety and data handling

- Tools, commands, and child processes inherit WinDbg's privileges. When WinDbg is running as administrator, the chat pane shows a dismissible warning for the lifetime of that pane.
- Debugger commands are not sandboxed. They can write files, load extensions, launch code, or use the network.
- Cancellation prevents further tool work and output release, but does not forcibly interrupt a WinDbg command already running.
- Review the active target before approving. Approval is tied to the displayed operation, not to a particular target.
- Chat text, submitted attachments, and approved output are sent to Copilot.
- Additional SDK tools and MCP servers can access resources outside WinDbg and are not a data-loss-prevention boundary.
- Raw Markdown HTML and automatic external images are disabled. The WebView cannot navigate externally or receive browser permission grants.

For the precise trust boundaries and lifecycle behavior, see [Design](design.md). For behaviors that still require manual host verification, see [Validation](validation.md).