# Nexus Orchestrator

Native Windows desktop app (WinUI 3, no Electron/WebView) that starts, stops, restarts,
and monitors every Nexus service from one window.

**Status:** Phases 0–2 are implemented: unpackaged x64 skeleton, the complete engine
(config loader, command resolver, process manager, job objects, bounded log pipeline,
health probes, restart policy, port ownership), and the WinUI shell (dashboard with
split-console tiles and bulk/subset controls, Settings-style service list with per-service
logs, start/stop/restart, profiles). The suite has 66 tests, including real process and
log integration tests.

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

1. Copy `services.example.json` to `services.json` (gitignored).
2. `repoRoot` defaults to `..`, which resolves to the `project nexus` root when the config
   sits next to the app.
3. Adjust commands, ports, profiles, and health checks as needed.

`services.example.json` already contains the 13 known targets:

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
  follows the service output live; the chevron opens that service in the Services tab.
  Monitor-only endpoints (Redis) do not get a console.
- **Status** — running / starting / attention / stopped counts in the header.

### Services

- **Settings-style list** — every target is a rounded
  [`SettingsCard`](https://github.com/CommunityToolkit/Windows) (4 px apart) with a monochrome
  header icon, name, detail line (ports / PID / health), and the status dot in the trailing
  content, matching Windows 11 Settings. Sections are **Docker / Backend / Frontend /
  Infrastructure**, each with a count; Docker targets always get their own section, and
  everything else follows the service's `group` field.
- **Service detail** — select any row (or a dashboard console) to open its full log, live
  filter, Start / Stop / Restart, Open URL, and Clear. Health checks and telemetry will live
  here later. The back arrow returns to the list.

The log view follows the tail, colours stderr/errors, filters live, and keeps at most 3000
lines in the UI (250 per dashboard tile). Nothing is started automatically on launch, so a
missing `.env` or Docker cannot surprise you.

Logs are also written to `%LOCALAPPDATA%\NexusOrchestrator\logs\<service>-<yyyyMMdd>.log`.
Set `NEXUS_ORCHESTRATOR_CONFIG` to point at a different `services.json`.

### Service definitions

Key fields (full schema in `DEVELOPMENT-PLAN.md` §5):

- `command` + `args` — resolved through `PATH`/`PATHEXT`; `.cmd`/`.bat` shims such as
  `npm` and `mvn` are wrapped in `cmd.exe`.
- `workingDirectory`, `envFile`, `env` — `{repoRoot}` is expanded; env-file values are
  merged and explicit `env` wins.
- `health` — `http` (status + optional body match) or `tcp`.
- `dependsOn` — dependency-ordered Start All (topological, validated for cycles).
- `restart` — `never` / `on-failure` / `always`, with backoff and crash-loop limits.
- `kind` — `process`, `docker`, or `endpoint` (monitor only). Docker targets run
  `docker compose up -d`; the app stays in Starting until that client exits with code 0,
  then marks Running once the health probe passes. A non-zero compose exit is reported as
  Failed instead of a false Running state.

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
- Windows command resolution (`npm`/`mvn` shims, `.ps1`, spaces, argument escaping)
- real process lifecycle: stdout capture, environment passing, tree kill, restart,
  duplicate-start rejection, clean shutdown
- log pipeline: ring-buffer eviction, batched events, disk persistence, daily rollover,
  service-id sanitization, merged snapshot cap, ProcessManager attachment
- health probes (HTTP status + body marker, TCP, missing configuration, failures)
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
