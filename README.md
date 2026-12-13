# Nexus Orchestrator

Native Windows desktop app (WinUI 3, no Electron/WebView) that starts, stops, restarts,
and monitors every Nexus service from one window.

**Status:** Phases 0–2 are implemented, with workspace-aware configuration and in-app
service management: unpackaged x64 skeleton, the complete engine (config loader, command
resolver, process manager, job objects, bounded log pipeline, health probes, restart policy,
port ownership), and the WinUI shell (dashboard with split-console tiles and bulk/subset
controls, Settings-style service list, per-service logs, workspaces, add/edit/remove
services with project detection, start/stop/restart, profiles, live telemetry). The suite has
146 tests, including real process, log, HTTP-endpoint and telemetry integration tests.

See [`DEVELOPMENT-PLAN.md`](DEVELOPMENT-PLAN.md) for the full roadmap, architecture, config
schema, and engineering decisions.

---

## Repository layout

```
nexus-orchestrator/
├─ nexus-orchestrator.slnx
├─ Nexus.Orchestrator/            # WinUI 3 app (UI + view models)
├─ Nexus.Orchestrator.Core/       # Engine: config, process manager, logs, health
├─ Nexus.Orchestrator.Core.Tests/ # xUnit tests (unit + real-process integration)
├─ services.example.json          # Service catalog template
├─ DEVELOPMENT-PLAN.md
└─ README.md
```

## Prerequisites

| Tool | Version used |
|------|--------------|
| .NET SDK | 10 or newer |
| Windows App Runtime | 2.x (already present on the dev machine) |
| Java | 25 (matches all Spring poms) |
| Maven | 3.9+ |
| Node.js | 24+ |
| Docker Desktop | for Keycloak |

Backends need the variables referenced by their `application.properties` (for example
`supabase_uid`, `supabase_password`, and NexusBuddy's `NEXUS_INTERNAL_*`). Put them in
`nexus/.env` or define them in the user environment.

## Build, test, run

```powershell
# from nexus-orchestrator/
dotnet build nexus-orchestrator.slnx -c Debug
dotnet test Nexus.Orchestrator.Core.Tests -c Debug

# Launch the desktop app (unpackaged)
dotnet run --project Nexus.Orchestrator
```

The app targets `x64` and is **unpackaged** (`WindowsPackageType=None`); MSIX is optional
and not required for development.

## Configuration

1. Copy `services.example.json` to `services.json` (gitignored) if you want to edit it by
   hand, or just launch the app: the curated template loads first and every change is saved
   to `services.json` next to it.
2. The document holds one or more **workspaces**. A workspace is a named root folder plus
   its own service list; `{repoRoot}` inside a service resolves to that workspace's root.
3. The document adapts itself to edits made in the app: adding/removing services and
   workspaces writes `services.json` atomically. The template itself is never rewritten.
4. Older flat documents (`repoRoot` + `services` at the top level) still load: the loader
   imports them as a workspace named after the root folder and saves them in the new shape
   on the next change.

```jsonc
{
  "activeWorkspace": "nexus",
  "workspaces": [
    {
      "id": "nexus",
      "name": "Project Nexus",
      "root": "..",                    // resolved against services.json; {repoRoot} = this
      "profiles": { "all": ["*"] },
      "services": [ /* see Service definitions below */ ]
    },
    {
      "id": "demo",
      "name": "Demo",
      "root": "C:\\work\\demo",
      "services": []
    }
  ]
}
```

`services.example.json` already contains the 13 known targets in the legacy flat format:

- Keycloak (Docker, 9090)
- IAM (8080), Core (8081), PMS (8083), DMS (8084), HR backend (8085), CMS (8086),
  NexusBuddy (8087)
- Redis local monitor (6060, endpoint only)
- HR Web (3000), Nexus Direct (3001), Nexus Admin (3002), Nexus Suite (3003)

CMS, NexusBuddy, and Redis are `autoStart: false` because they depend on additional
infrastructure (Redis/Kafka/API keys).

## Using the app

The left navigation has two sections.

### Dashboard

- **Action bar** — Start all, Stop all, Restart all, plus **Run selected…**, which opens a
  checklist of every runnable service with Start / Stop / Restart buttons for that subset.
  Profiles and the explicit "Start auto-start set" button live on the second row.
- **Split consoles** — every service that is running, starting, or unhealthy gets its own
  console tile, tiled like Windows Terminal panes and sorted by catalog order. Each tile
  follows the service output live and has a floating **Wrap** toggle in its top-right corner
  for long lines; the chevron opens that service in the Services tab. Restarting a service
  clears its tile first. Monitor-only endpoints (Redis) do not get a console.
- **Status** — running / starting / attention / stopped counts in the header.

### Services

- **Workspace bar** — the active workspace picker plus **New workspace**, **Edit**, and
  **Remove**, and the **Add service** button. Each workspace has its own root folder and
  service list; switching workspaces stops the previous services, reloads the engine, and
  remembers the choice in `services.json`.
- **Settings-style list** — every target is a rounded
  [`SettingsCard`](https://github.com/CommunityToolkit/Windows) (4 px apart) with a monochrome
  header icon, name, detail line (ports / PID / health), a compact live metrics line
  (`CPU 3% · 412 MB · 2m 14s · 2 err/min`), and the status dot in the trailing
  content, matching Windows 11 Settings. Sections are **Docker / Backend / Frontend /
  Infrastructure**, each with a count; Docker targets always get their own section, and
  everything else follows the service's `group` field. An empty workspace shows a short
  "add your first service" state instead of a blank page.
- **Add / edit service** — point at a folder and the type, name, start/stop commands, port,
  and health URL are detected from `pom.xml` (backend, `mvn spring-boot:run`, Spring port),
  `package.json` (frontend or backend depending on dependencies, `npm run dev`, Vite/CRA/
  Angular ports), or a Docker Compose file (`docker compose up -d`/`stop`, first host port).
  Everything in the dialog stays editable — name, type (Backend / Frontend / Docker),
  commands, arguments, port, and health URL. New services are written relative to the
  workspace root (`{repoRoot}/…`) so the catalog stays portable.
- **Service detail** — select any row (or a dashboard console) to open its full log, live
  filter, Start / Stop / Restart, **Open** (opens the service's project folder in File
  Explorer), Edit, Remove, and Clear. Filtering highlights every match in the log, and
  restarting clears the visible output before the new run. Live CPU, memory, uptime and
  error/warning rates come from the telemetry sampler (Tier 0) and appear on the card, the
  detail header and each dashboard tile. The back arrow returns to the list.
- **Telemetry** — one row per service with source (Process / Actuator / Scrape / Docker),
  health dot, health components, and a compact metrics line: CPU, RSS, threads, uptime,
  request rate, p95, heap, GC, DB pool, event-loop lag and error rate, as available. Spring
  services that expose actuator add heap, request rate, p95, Hikari and GC; containers add
  `docker stats`; everything else falls back to process metrics. **Copy metrics** puts a
  tab-separated snapshot on the clipboard. Nothing is stored or exported to a metrics server.
- **Traces** — when `traceUiUrl` is set, a 32-hex trace id in any log line (Spring's
  `[service,traceId,spanId]`, `trace_id=…`, or a bare id) becomes a link to that trace in
  Jaeger, and the Telemetry page shows **Open Jaeger**.

The log view follows the tail, colours stderr/errors, filters live, and keeps at most 3000
lines in the UI (250 per dashboard tile). Nothing is started automatically on launch, so a
missing `.env` or Docker cannot surprise you.

Logs are also written to `%LOCALAPPDATA%\NexusOrchestrator\logs\<service>-<yyyyMMdd>.log`.
Set `NEXUS_ORCHESTRATOR_CONFIG` to point at a different `services.json`.

### Service definitions

Key fields (full schema in `DEVELOPMENT-PLAN.md` §5):

- `command` + `args` — resolved through `PATH`/`PATHEXT`; `.cmd`/`.bat` shims such as
  `npm` and `mvn` are wrapped in `cmd.exe`.
- `workingDirectory`, `envFile`, `env` — `{repoRoot}` expands to the active workspace root;
  env-file values are merged and explicit `env` wins.
- `health` — `http` (status + optional body match) or `tcp`.
  `acceptedStatuses` optionally accepts exact codes or inclusive ranges, such as
  `["200-399"]`; connection failures and 5xx responses are never healthy.
- `dependsOn` — dependency-ordered Start All (topological, validated for cycles).
- `restart` — `never` / `on-failure` / `always`, with backoff and crash-loop limits.
- `kind` — `process`, `docker`, or `endpoint` (monitor only). Docker targets run
  `docker compose up -d`; the app stays in Starting until that client exits with code 0,
  then marks Running once the health probe passes. A non-zero compose exit is reported as
  Failed instead of a false Running state.
- `telemetry` — optional. `kind` is `auto` (default), `process`, `actuator`, `scrape`,
  `docker`, or `none`; optional `baseUrl` (derived from the first port), `healthPath`,
  `metricsPath`, `intervalSeconds` (1–300, default 5), `timeoutSeconds` (1–30, default 1),
  `headers`, and `dockerContainer`. `scrape` means "exposes metrics in the Prometheus text
  exposition format" — no Prometheus server is involved. Tier 0 (process + log statistics)
  needs no configuration and works for every service.
- `traceUiUrl` (root) — optional Jaeger UI base URL, for example
  `http://localhost:16686`. Trailing slashes are trimmed; without it, trace ids stay plain
  text and no dead links appear.

The catalog also declares **Jaeger** as a normal Docker service (`nexus-jaeger`,
`jaegertracing/all-in-one:1.62`). It listens on 4317/4318 (OTLP) and serves its UI on 16686;
storage is in memory and capped at 20 000 traces. The Spring services export spans there when
Jaeger is running; start it from the Services list (or the `all` profile) before expecting
traces. Each service's log line carries `[<service>,<traceId>,<spanId>]`, which is what the
orchestrator parses.

## Prerequisites checklist

- [ ] `nexus/.env` exists with the Supabase/NexusBuddy variables (or they are set globally).
- [ ] Keycloak realm `nexus` exists (the services reference
      `http://localhost:9090/realms/nexus/...`).
- [ ] `mvn -f nexus/NexusEncryption/pom.xml install -DskipTests` has been run once so CMS
      can resolve `NexusEncryption`.
- [ ] `node_modules` exists in each `nexus-ui/*` app.
- [ ] Redis is running on 6060 if CMS is started.

> If Docker reports a container-name conflict, an old Keycloak container belongs to a
> different compose project. The catalog uses `nexus/iam/docker-compose.yml`, which owns
> `keycloak` and `keycloak-postgres`; remove stray containers with
> `docker rm -f keycloak keycloak-postgres` before starting again.

## Tests

The suite currently covers:

- `.env` parsing (comments, quotes, escapes)
- config validation (duplicates, unknown dependencies, cycles, profiles, health)
- workspace documents: active workspace flattening, legacy migration, duplicate/unknown
  workspace ids, writer round-trips, `{repoRoot}` scoping per workspace
- service detection from `pom.xml` (name + Spring port), `package.json` (Vite/CRA/Angular
  ports, Node backends), Docker Compose (service name + host port), and lone Dockerfiles
- id slugs and unique suffixes; command-line splitting/escaping round-trips
- Windows command resolution (`npm`/`mvn` shims, `.ps1`, spaces, argument escaping)
- real process lifecycle: stdout capture, environment passing, tree kill, restart,
  duplicate-start rejection, clean shutdown
- log pipeline: ring-buffer eviction, batched events, disk persistence, daily rollover,
  service-id sanitization, merged snapshot cap, ProcessManager attachment
- health probes (HTTP status + body marker, TCP, missing configuration, failures)
- telemetry: Prometheus text parsing (labels, escapes, NaN/Inf, timestamps), histogram p95,
  `auto` resolution, actuator/scrape adapters (real loopback HTTP server), request and GC
  rate deltas, snapshot merging, endpoint 404 hints
- trace token splitting for the Spring log pattern, `trace_id=…` forms and bare 32-hex ids;
  Jaeger URL building with and without a `{traceId}` template
- port ownership via the IP Helper API
- supervisor behaviour: readiness gating, endpoint monitoring, dependency order,
  crash-loop restarts, multi-service start/stop/restart, clean stop, log capture through
  the hub
- repository-root discovery for configs loaded from a bin folder

Run with `dotnet test Nexus.Orchestrator.Core.Tests`.

## Notes

- The engine uses Win32 Job Objects so a crashed orchestrator cannot leave orphan JVMs or
  Node processes behind.
- Logs are held in a 20k-line ring buffer per service (3000 in the UI) and also written to
  `%LOCALAPPDATA%\NexusOrchestrator\logs\{serviceId}-{yyyyMMdd}.log`; the UI receives
  coalesced batches at ~10 Hz.
- Docker targets (`docker compose up -d`) are tracked by their health check; Stop runs the
  configured `stopCommand` instead of killing the short-lived docker client.
- `mvn spring-boot:run` and `npm run dev` fork children, so the UI shows the job's process
  count and the PID actually listening on the service port.
