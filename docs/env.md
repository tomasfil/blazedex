# BlazeDex MCP — Environment Variable Reference

BlazeDex inherits its configuration from the process that launches the
MCP server. There are four environment variables you can set.
The most reliable way to set them is through the `env` block of your
`.mcp.json` file (see `docs/mcp.json.example`), because the
configuration travels with the project. Setting them at the user-shell
level also works but depends on whichever shell your editor inherits
from.

## Variables

### `BLAZEDEX_SOLUTION`

Full path to your Blazor solution file (`.sln`). **Preferred over
`BLAZEDEX_PROJECT`** — solution mode loads every project in the
solution and exposes solution-wide queries (cross-project component
usages, dependency-graph drift handling, render-mode lints across
the whole graph).

- **Type:** string (absolute path)
- **Default:** unset
- **Required:** yes (or set `BLAZEDEX_PROJECT` instead)
- **Example (Windows):** `C:\path\to\YourApp.sln`
- **Example (macOS/Linux):** `/Users/you/src/YourApp.sln`

When both `BLAZEDEX_SOLUTION` and `BLAZEDEX_PROJECT` are set,
`BLAZEDEX_SOLUTION` wins. The single-project fallback is only used
when `BLAZEDEX_SOLUTION` is unset.

### `BLAZEDEX_PROJECT`

Full path to a single Blazor `.csproj`. **Single-project fallback** —
useful when a solution is too large or too broken to load wholesale.
You lose cross-project queries (the dependency graph terminates at
the project boundary) but retain everything inside the chosen
project.

- **Type:** string (absolute path)
- **Default:** unset
- **Required:** yes (or set `BLAZEDEX_SOLUTION` instead)
- **Example (Windows):** `C:\path\to\YourApp\src\YourApp.Client\YourApp.Client.csproj`
- **Example (macOS/Linux):** `/Users/you/src/YourApp/src/YourApp.Client/YourApp.Client.csproj`

### `BLAZEDEX_WATCHER`

Toggle for the passive `FileSystemWatcher` fast-path hint. Set to
`0` or `false` (case-insensitive) to disable the watcher entirely;
any other value (or unset) keeps it enabled.

- **Type:** boolean-ish string (`0` / `1` / `true` / `false`)
- **Default:** enabled
- **Example:** `BLAZEDEX_WATCHER=0`

The stat-based fingerprint check **always** runs as the
authoritative correctness check on every tool call, so disabling
the watcher does not introduce stale results — it only disables
the in-process latency hint that lets BlazeDex skip the
~50ms fingerprint walk during the verified-clean window.

Disable the watcher when:

- Your project lives on a network share (SMB / CIFS) that silently
  drops `FileSystemWatcher` events.
- Your project lives on a WSL ↔ Windows bridge path — the bridge
  drops events on bursts.
- You suspect rapid programmatic edits are slipping through the
  fast-path window and you want every tool call to run the full
  stat walk.

### `BLAZEDEX_VERIFIED_CLEAN_WINDOW_MS`

Length of the watcher fast-path "verified clean" window, in
milliseconds. When the watcher has reported clean status within the
last N milliseconds, the next tool call skips the stat-walk and
serves directly from the in-memory Tier 1 cache.

- **Type:** integer (milliseconds)
- **Default:** `250`
- **Range:** any non-negative integer; set to `0` to effectively
  disable the fast-path (every call runs the full stat walk).
- **Example:** `BLAZEDEX_VERIFIED_CLEAN_WINDOW_MS=100`

Lower the value if you suspect rapid filesystem changes are slipping
through the window. Raise it (e.g., to `1000`) on quiet projects
where the latency hint is the dominant cost.

## Per-OS setup

### Windows (PowerShell or `cmd.exe`)

Set the variable as a **persistent user environment variable** so
every shell and editor session inherits it:

```powershell
setx BLAZEDEX_SOLUTION "C:\path\to\YourApp.sln"
```

After running `setx`, restart your editor (Claude Code, VS Code,
etc.) so the new process inherits the variable. To verify:

```powershell
echo %BLAZEDEX_SOLUTION%
```

For per-project scoping, prefer the `env` block in `.mcp.json`
over `setx` — the JSON config travels with the repo, while
`setx` is global to your user account.

### macOS / Linux (bash)

Add the export to `~/.bashrc`:

```bash
echo 'export BLAZEDEX_SOLUTION="/Users/you/src/YourApp.sln"' >> ~/.bashrc
source ~/.bashrc
```

Restart your editor session so the new process inherits the
variable. Verify with `echo $BLAZEDEX_SOLUTION`.

### macOS / Linux (zsh)

Add the export to `~/.zshrc`:

```bash
echo 'export BLAZEDEX_SOLUTION="/Users/you/src/YourApp.sln"' >> ~/.zshrc
source ~/.zshrc
```

Restart your editor session so the new process inherits the
variable. Verify with `echo $BLAZEDEX_SOLUTION`.

## Per-project scoping (recommended)

Setting environment variables at the OS level is global to your
user account. The cleanest scoping is to set them per-project
through the `env` block of `.mcp.json`:

```json
{
  "mcpServers": {
    "blazedex": {
      "command": "dotnet",
      "args": ["C:\\tools\\blazedex-mcp\\BlazeDex.Mcp.dll"],
      "env": {
        "BLAZEDEX_SOLUTION": "C:\\path\\to\\YourApp.sln",
        "BLAZEDEX_VERIFIED_CLEAN_WINDOW_MS": "250"
      }
    }
  }
}
```

The `env` block is injected into the MCP server process at launch
time. It does not pollute your user environment, it travels with
the repo, and it is the only setup you need on a fresh checkout.

See `docs/mcp.json.example` for a complete template.
