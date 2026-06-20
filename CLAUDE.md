# CLAUDE.md — codeboarding-mcp

Context for any Claude/Codex session working in this repo. Read this first.

## What this is

`codeboarding-mcp` is a **.NET 9 MCP server** that wraps the open-source
[CodeBoarding](https://github.com/CodeBoarding/CodeBoarding) CLI to give a repo **living
architecture docs**: it cheaply detects when a codebase's architecture has *meaningfully*
changed, and only then regenerates CodeBoarding's markdown + mermaid map — keeping a RAG / coding
agent fresh without paying for an LLM run on every commit.

It is **public and shareable**. It is generic: anyone with repos + an LLM (local Ollama or cloud)
can use it. The wider PeopleWorks ecosystem it plugs into (the private **PeopleWorks.Relay** hub /
"Super RAG") is **NOT** part of this repo and must not be referenced or vendored here.

### Why it exists
CodeBoarding has a CLI, a GitHub Action, and a VS Code extension — but **no MCP server**. This
fills that gap, and adds the part CodeBoarding doesn't: cheap, no-LLM **drift detection** so remaps
happen only when the architecture actually shifts. Composes with any MCP host: ask a terminal that
has this MCP to update its map and it runs **locally** — code never leaves the machine.

## Architecture

```
src/CodeboardingMcp/
  Program.cs                     MCP stdio host (logs to STDERR — stdout is the MCP channel)
  Tools/CodeboardingTools.cs     the 4 MCP tools (status / map / get / configure)
  Model/LlmProvider.cs           generic provider {kind, model, baseUrl, apiKeyEnv}
  Model/RepoManifest.cs          per-repo state at <repo>/.codeboarding/.manifest.json
  Drift/Fingerprint.cs           cheap architectural-surface hash (Roslyn for C#)
  Drift/DriftCalculator.cs       compares fingerprints → drift score + stale flag
  Drift/DriftResult.cs           drift DTO
  Llm/ProviderEnvironment.cs     maps a provider → the exact env vars CodeBoarding reads
  CodeBoarding/CodeboardingRunner.cs   shells out to the codeboarding CLI
```

### The 4 tools
- `codeboarding_status(repoPath)` — cheap, **no LLM**: drift score + stale flag + recommendation.
- `codeboarding_map(repoPath, mode=auto|full|incremental, force?)` — **expensive**: runs the CLI,
  writes `<repo>/.codeboarding/`, updates the drift baseline on success.
- `codeboarding_get(repoPath, section?)` — read the generated map back (markdown) for a RAG/agent.
- `codeboarding_configure(repoPath, kind, model, baseUrl?, apiKeyEnv?, …)` — set the per-repo
  provider/threshold in the manifest.

## How CodeBoarding selects a provider (critical — learned from its source)

Provider is chosen **purely by environment variable presence** (`agents/llm_config.py`), and it
**errors if more than one provider is selected**. Model is set via `AGENT_MODEL` / `PARSING_MODEL`.
Therefore `CodeboardingRunner` **scrubs every selection env var** (`ProviderEnvironment.SelectionVars`)
from the child process, then sets only the chosen provider's vars. Provider mapping:
- **Ollama** → `OLLAMA_BASE_URL` (+ `OLLAMA_API_KEY` only for Ollama Cloud). Keyless local.
- **Anthropic** → `ANTHROPIC_API_KEY`.
- **OpenAI-compatible** (DeepSeek/OpenRouter/LiteLLM/…) → `OPENAI_BASE_URL` + `OPENAI_API_KEY`
  (placeholder key allowed for keyless local endpoints).

No `config.toml` and no `USERPROFILE` redirect needed — env vars alone fully control it.

## Drift detection (the value-add)

`Fingerprint.Compute` builds a per-file "architectural surface" hash, cheaply, **without an LLM**:
- **C# (`.cs`)** → public/protected/internal type & member signatures via Roslyn. Comment /
  implementation edits do **not** move the hash — only API-surface changes do.
- **Dependency manifests** (`*.csproj`, `package.json`, `requirements.txt`, …) → full content hash.
- **Other source files** → path-only hash (add/remove/rename counts; content edits don't).
  *v1 limitation: true surface drift is C#-only.*

`DriftCalculator.Compare` → drift score = changed components / union; `stale` when
`score ≥ manifest.DriftThreshold` (default 0.15). No prior manifest ⇒ always stale (full map).

## Build & run

```powershell
dotnet build src/CodeboardingMcp/CodeboardingMcp.csproj -c Release
dotnet run   --project src/CodeboardingMcp/CodeboardingMcp.csproj   # starts the stdio MCP server
```

Register with an MCP host (paths are examples):
```bash
claude mcp add codeboarding -- dotnet C:\Proyecto\codeboarding-mcp\src\CodeboardingMcp\bin\Release\net9.0\codeboarding-mcp.dll
```

## Environment prerequisites (already set up on Pedro's machine, 2026-06-19)

- **.NET SDK 10** (builds `net9.0`).
- **Python 3.13** at `C:\Users\peopl\AppData\Local\Programs\Python\Python313\python.exe`
  (CodeBoarding requires `>=3.12,<3.14`; system also has 3.14 which is **unsupported**).
- **codeboarding 0.12.3** CLI installed via pipx at `C:\Users\peopl\.local\bin\codeboarding.exe`
  (+ `codeboarding-setup.exe`, already run → language servers downloaded). Override the CLI path
  with env `CODEBOARDING_CLI`.
- **Ollama** v0.30.3 with `qwen2.5-coder:7b` pulled. GPU = Nvidia 8 GB (7b is the right size).

## CodeBoarding CLI cheat-sheet

```
codeboarding full --local <repo> --output-dir <repo>\.codeboarding --depth-level N [--force]
codeboarding incremental --local <repo> ...
```
Output: `<repo>/.codeboarding/` (markdown + mermaid). `full` is the implied default command.

## Conventions
- Stdout is sacred (MCP protocol). All logging goes to **stderr**.
- Keep this repo free of any PeopleWorks-private references (Relay, client names, internal hubs).
- License: MIT.

## How the CLI output is consumed (resolved 2026-06-19 — was a bug, now fixed)

The local `codeboarding` CLI (`full`/`incremental`) writes **`analysis.json`** (+ `health/`,
`cache/`, `logs/`, `static_analysis.pkl`) to the output dir — it does **NOT** emit `.md` files.
Markdown/mermaid is rendered by CodeBoarding's GitHub Action / hosted service, not the CLI.

Therefore (now implemented in `CodeBoarding/AnalysisReader.cs`):
- **`codeboarding_get`** reads & parses `<repo>/.codeboarding/analysis.json`. Top-level keys:
  `metadata, description, files, methods_index, components, components_relations`. Each component
  has `name` + `description`; each relation has `src_name / dst_name / relation`. It rebuilds the
  mermaid graph + a summary from those, and supports per-component drill-down.
- **`codeboarding_map`** treats the run as a success (and moves the drift baseline) only when
  `analysis.json` was actually written — not merely on exit code 0.

Reference: this is exactly how the RunCommandsService component map was built by hand from
`analysis.json` (see that repo's README "Component map"). Verified: local Ollama 7B is too weak
(hallucinates components, validation 0–5/30); cloud (Anthropic, public repos only) gives quality.

## Status / next steps (in order)
1. ✅ **Fixed `codeboarding_get` + `map` success check to use `analysis.json`** (2026-06-19).
   New `CodeBoarding/AnalysisReader.cs` parses `description / components / components_relations`,
   rebuilds the mermaid graph, and renders overview + per-component drill-down. `map` now only
   reports success / moves the drift baseline when `analysis.json` was actually written
   (`HasAnalysis`), surfacing `producedAnalysis` + a `note` when the CLI exits 0 but emits nothing.
2. ◐ **Smoke test**: `configure → status` verified end-to-end (ollama, qwen2.5-coder:7b); the
   provider env wiring, CLI launch, and static-analysis phase all work. `map` reproduced the
   documented **7B-too-weak** caveat (validation 0/20, 300–600 s timeouts, no `analysis.json` after
   ~30 min) so it was aborted. The `get` parse/render path was instead validated **deterministically**
   against a fixture `analysis.json` (overview + drill-down + missing-component error all correct).
   ⏭ For a real-quality map, run on a **public** repo with a cloud provider (Anthropic).
3. ⏭ Stronger non-C# drift (exported-symbol extraction) beyond path-only.
4. ⏭ Auto-triggers later (git hook / scheduled sweep) — v1 is in-session/agent-driven only.
5. ⏭ README badges, CI, GitHub publish. (LICENSE + .gitignore already present.)

✅ v1 builds clean: 4 tools, Roslyn drift, generic provider, single-provider env scrubbing.
