# JerryChart

[![CI Build](https://github.com/blowdart/JerryChart/actions/workflows/ci-build.yml/badge.svg?branch=main)](https://github.com/blowdart/JerryChart/actions/workflows/ci-build.yml?query=branch%3Amain) [![CodeQL](https://github.com/blowdart/JerryChart/actions/workflows/codeql.yml/badge.svg?branch=main)](https://github.com/blowdart/JerryChart/actions/workflows/codeql.yml?query=branch%3Amain) [![Dependency Review](https://github.com/blowdart/JerryChart/actions/workflows/dependency-review.yml/badge.svg?event=pull_request)](https://github.com/blowdart/JerryChart/actions/workflows/dependency-review.yml?query=event%3Apull_request)

**Jerry No** tracks Bluesky's collective failure to make Jerry Chen reconsider
his choices. It records replies containing "Jerry no", distinguishes replies
to the correct Jerry from everyone else, and displays counts, user rankings,
and monthly charts.

![Jerry No dashboard showing reply totals, the five most-replied-to posts, a monthly reply chart, the top ten users, and processing status.](docs/images/jerrychart-website.png)

Built with .NET 10, Aspire 17.0, MySQL 8.4, and Next.js with shadcn/ui and
Tailwind CSS. Historical replay resumes from durable checkpoints before
switching to live Jetstream monitoring. Statistics reflect data recorded so
far, not necessarily complete historical coverage.

The .NET API, monitor, and AppHost use Nerdbank.GitVersioning with a `1.0`
base version and print their assembly version at startup. The frontend image
embeds its source commit SHA during the Docker build and links that build
identity from the footer; local builds without a valid SHA display
“Development build”.

API and monitor console log entries include UTC timestamps with millisecond
precision (`yyyy-MM-dd HH:mm:ss.fff UTC`), including monitor configuration errors
reported before the host starts.

| Project | Role |
| --- | --- |
| `JerryChart.AppHost` | Orchestrates MySQL, the API, CLI, and frontend |
| `JerryChart.Api` | Serves Jerry no statistics through HTTP; Aspire resource `api` |
| `JerryChart.Monitor` | Replays Jetstream, records matching replies and durable progress in MySQL; Aspire resource `monitor` |
| `JerryChart.Data` | Shared MySQL connection registration and parameterized queries |
| `JerryChart.ServiceDefaults` | Aspire telemetry, discovery, and health checks |
| `JerryChart.Web` | Next.js App Router frontend with shadcn/ui components |
| `JerryChart.Tests` | MSTest tests running on Microsoft.Testing.Platform |

## Production container images

Build all three Linux images from the repository root. The .NET Dockerfile has
separate `api` and `monitor` targets; the frontend runs Next.js standalone output.
All three containers run as non-root users and listen on port 8080.
These are framework-dependent .NET deployments, not native AOT publishes.

```powershell
git clone --bare --no-hardlinks . .docker-git
docker build --target api -t jerrychart-api:local .
docker build --target monitor -t jerrychart-monitor:local .
docker build -f JerryChart.Web\Dockerfile -t jerrychart-web:local .
```

Use a full-history Git checkout. The bare clone supplies self-contained Git
metadata to the backend build stage, including when building from a worktree
whose `.git` file points outside the Docker context. Recreate `.docker-git`
before building a different commit. Missing metadata fails the Docker build
rather than silently stamping every release `1.0.0`. Only publish output enters
the runtime images; Git data stays in the build stage. The release workflow
prepares this metadata from its verified source checkout.

Production images are intended for the existing DigitalOcean Container Registry,
using separate `jerrychart-api`, `jerrychart-monitor`, and `jerrychart-web`
repositories alongside unrelated applications. Packaging does not publish images
or deploy services automatically. A release should select all three images from
one tested commit and record their immutable digests.

Deploy Web as the public App Platform service, API as an internal-only service,
and Monitor as a single worker instance. AppHost is local orchestration and is not
part of these images. Set Web's runtime `API_BASE_URL` to the API's internal URL;
never expose it through a `NEXT_PUBLIC_` variable. Neither the API nor the database
needs a public application route.

Supply `ConnectionStrings__jerrychart` separately to API and Monitor using
App Platform encrypted runtime variables and dedicated database users. For
DigitalOcean Managed MySQL, use `SslMode=VerifyFull` and `SslCa` pointing to the
cluster CA certificate provisioned inside each container at deployment time.
Do not bake credentials into images or disable certificate verification.
The build context excludes local environment files and certificate/key files.
Web needs no database credentials. Monitor additionally needs the encrypted
runtime `Jetstream__ApiKey`; keep it stopped until the migrated database and
production configuration have been verified.

Both .NET services currently initialize the shared schema at startup, so their
database grants must cover those operations, not just normal queries. Configure
startup grace periods for schema initialization. Use `/health` for API readiness
and `/alive` for liveness; see the health-check guidance below for the monitor.
Database rollback requires its own migration and backup strategy; reverting
container images does not revert schema changes.

### Publishing release images

The **Publish images and deploy** GitHub Actions workflow is manually dispatched
from `main`. It requires completed successful push runs of CI Build, CodeQL, and
the GitHub Actions security scan for that exact commit. It does not rerun failed
checks. It builds without DigitalOcean credentials, then transfers the images
to a separate publish job using the GitHub environment named **`release`**.

Create that environment in repository **Settings > Environments** before running
the workflow. Restrict deployment branches to `main` and configure required
reviewers if supported by the repository's GitHub plan. Add
`DIGITALOCEAN_ACCESS_TOKEN` as an **environment secret**, not a repository secret.
Use a dedicated DigitalOcean token with only the registry permissions needed
to log in and push images; it does not need App Platform deployment or database
administration access. Registry credentials expire after 15 minutes.

The registry plan must allow four repositories in total: the existing `maddybot`
repository plus the three JerryChart repositories. Images are tagged with the
source commit, workflow run ID, and attempt number; there is no floating `latest`
tag. The build-time tag is retained with the image
artifact so publish-only retries reuse the original images and tags.
The publish job records the three immutable image
references in its summary and in the `release-image-references` artifact. A
failed push can leave a partial set in the registry: only use a release after the
entire workflow succeeds and all three references have been recorded.

### Deploying published images

After publication, the same workflow waits at the **`production`** GitHub
environment before updating App Platform. Create this environment before running
the workflow, restrict its branches to `main`, and configure required reviewers
to require production approval (subject to GitHub plan support). Add:

- Environment variable **`DIGITALOCEAN_APP_ID`**: `01d3cf77-d726-443d-813f-2b08e26db2ef`.
- Environment secret **`DIGITALOCEAN_ACCESS_TOKEN`**: a separate deployment token
  with `app:update` and its required scopes `app:read`, `regions:read`,
  `sizes:read`, and `actions:read`. Include `database:read` for validation of
  the attached managed database and `vpc:read` for private-network visibility.
  If DigitalOcean explicitly rejects credential resolution, it may also require
  `database:view_credentials`; this exposes database credentials and should not
  be granted speculatively. It does not need registry push, app create/delete,
  or database write. DigitalOcean
  scopes are team-wide, not restricted to this app; the script also validates
  the app and component identities. Keep the `release` token registry-only.

The deploy job downloads the published tag rather than recomputing it, including
on deploy-only retries. It reads the existing app spec and changes only the image
tag (replacing an image digest if present) for services `jerrychart-api` and
`jerrychart-web` and worker `jerrychart-monitor`. Networking, health checks,
instance counts, startup commands, database bindings, and encrypted environment
values are preserved. The full spec remains in memory: it is never logged or
uploaded as an artifact. Unexpected component names or registry sources fail
before updating the app.

**This is a full app-spec replacement, not an image-only PATCH.** Omitting
`vpc` from the submitted spec disconnects the app's private network. Before any
write, the script requires the fetched spec to contain a valid, nonempty VPC ID,
then requires its immediate recheck to contain the same ID. No VPC ID is
hard-coded or separately configured. The active deployment's spec must also
expose the same VPC before any update. Missing, malformed, or changed VPC data aborts without
submitting an update, including when permissions hide the network. It never
fills in missing network data from defaults or a historical deployment. Ensure
the token can read the complete configuration; adding permissions alone is not
proof of visibility. The guard must pass with the actual release token.
The update response and every monitored deployment spec must also retain the
required VPC. A mismatch after acceptance fails with explicit incident guidance;
it cannot undo an already accepted update and does not attempt another write.
An exception during the update call, including a truncated response or connection
reset, reports an uncertain outcome: the provider may already have accepted the
update. Inspect App Platform Networking and Activity before retrying; the script
does not automatically retry the write or submit a rollback.
Do not rerun an older workflow attempt to pick up this fix: retries use that
run's original workflow and source commit.

Do not edit the app configuration or start a manual deployment while this job
runs. Workflow releases are serialized; a pending/running or pinned deployment
and configuration changes detected before submission stop the job. DigitalOcean
does not provide an atomic conditional spec update, so this cannot lock out
simultaneous control-panel edits.

The job waits up to 30 minutes for the exact deployment returned by the update
to become `ACTIVE`, verifies its spec, and records its ID and image tag in the
workflow summary. Failure, cancellation, supersession, or timeout fails the job;
inspect that deployment's **Activity** details in App Platform before retrying.
API errors do not dump response bodies or secrets. There is no automatic rollback
or database/checkpoint reset. An already active identical release is a no-op.
Canceling the GitHub job does not cancel a deployment already submitted to
DigitalOcean. If an API write times out, inspect App Platform before retrying:
the update may have been accepted even though its response was lost.

## Minimum requirements

| Requirement | Minimum / supported setup | Installation |
| --- | --- | --- |
| .NET SDK | **10.0.100**, or a later stable .NET 10 feature band selected by `global.json`; the runtime alone is insufficient | [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) |
| Node.js and npm | **Node 26.x**, matching CI and the frontend's Node type definitions | [Node.js](https://nodejs.org/en/download) (npm is included) |
| Container engine | Docker running **Linux containers**, able to pull and run `mysql:8.4` | [Docker Desktop](https://docs.docker.com/desktop/) on Windows/macOS, or [Docker Engine](https://docs.docker.com/engine/install/) on Linux |
| Git | Required to clone the repository | [Git](https://git-scm.com/downloads) |
| Aspire CLI | **17.0.2** to run `aspire` directly; `dotnet run` can resolve the matching CLI bundle | [Aspire CLI installation](https://aspire.dev/get-started/install-cli/) |
| Jetstream archive API key | Required for the monitor's historical replay | [Bluesky Protocol Services account](https://bsky.network/account#api-keys-section-heading) |

On Windows, install the main tools with PowerShell and WinGet:

```powershell
winget install --id Microsoft.DotNet.SDK.10 --exact
winget install --id OpenJS.NodeJS.LTS --exact
winget install --id Docker.DockerDesktop --exact
winget install --id Git.Git --exact
```

Restart your terminal afterwards. Start Docker Desktop and select Linux
containers; on Windows, complete Docker's WSL 2 setup if prompted. On macOS or
Linux, use the installers linked above for your platform. MySQL does **not**
need to be installed separately: Aspire starts it in Docker.

For `aspire run`, install the CLI after installing .NET:

```powershell
dotnet tool install --global Aspire.Cli --version 17.0.2
```

If already installed, use `dotnet tool update --global Aspire.Cli --version
17.0.2`, or keep a compatible newer version. No separate Aspire workload is
required. Verify the tools before starting:

```powershell
dotnet --version
node --version
npm --version
docker info
aspire --version
```

The last command is optional if you will use only `dotnet run`.

## First-time setup

Clone this repository and open a terminal in the directory containing
`JerryChart.slnx`. The following examples use PowerShell; the `dotnet` and
`aspire` commands also work in other shells.

### Get and configure a Jetstream key

1. Open the [Bluesky Protocol Services account page](https://bsky.network/account#api-keys-section-heading) and sign in or create an account.
2. In the API keys section, create a key for accessing the Jetstream archive and copy it. This is **not** a Bluesky app password.
3. Check the service's current archive access, pricing, and bandwidth quota before starting a full historical replay.

Archive downloads are metered. The first replay starts at sequence zero and
can take substantial time and consume quota. The key is required even though
the later live stream is public.

Store both the archive key and a strong MySQL password in **AppHost user
secrets**, from the repository root:

```powershell
dotnet user-secrets set "Parameters:jetstream-api-key" "<your archive API key>" --project JerryChart.AppHost
dotnet user-secrets set "Parameters:mysql-password" "<your MySQL password>" --project JerryChart.AppHost
```

Replace the placeholders with your actual values. Both run methods below load
these same secrets from the AppHost project. AppHost passes the archive key to
the monitor as `Jetstream__ApiKey` and supplies database connection strings to
the API and monitor automatically. Setting only `Jetstream__ApiKey` in the
parent shell does not configure the AppHost's `jetstream-api-key` parameter.

User secrets are development storage, **not encrypted storage**. Never commit
keys, passwords, or connection strings. Commands containing literal secrets
may also remain in shell history. As an alternative to persistent user secrets,
configure AppHost parameters in the current PowerShell session using the exact
parameter names, including hyphens:

```powershell
[Environment]::SetEnvironmentVariable("Parameters__jetstream-api-key", "<your archive API key>", "Process")
[Environment]::SetEnvironmentVariable("Parameters__mysql-password", "<your MySQL password>", "Process")
```

These process-scoped settings apply to commands launched from that shell and
override user secrets. For deployed environments, use your platform's secret
store instead.

### Trust the development certificate

```powershell
dotnet dev-certs https --trust
```

Follow any platform-specific certificate trust instructions printed by .NET.
An HTTP-only development launch is also available below.

## Run the complete application

Run **one** of these commands from the repository root, not both simultaneously.
Both start the same AppHost and the complete application.

### Using Aspire CLI

```powershell
aspire run --apphost JerryChart.AppHost\JerryChart.AppHost.csproj
```

### Using dotnet

```powershell
dotnet run --project JerryChart.AppHost
```

A global Aspire CLI installation is **not required** for this option. Aspire
can resolve the matching orchestration bundle through the .NET SDK.

For an isolated development run, set `AppHost__UsePersistentMySql=false` to
use a disposable MySQL container without the development volume, and
`AppHost__StartMonitor=false` to leave the monitor stopped until explicitly
started. Both settings default to `true`. The startup smoke test uses these
settings to verify both launch commands and migration of synthetic legacy
user secrets without using the development database or contacting Jetstream.

Open the dashboard URL printed by Aspire, then open the **web** endpoint.
The API appears in the dashboard as **api**, and the command-line app as **monitor**.
The frontend disables Turbopack's persistent development cache to avoid the
[Next.js 16.4 restart/HMR reload loop](https://github.com/vercel/next.js/issues/100251)
when Aspire probes `/health` before an existing browser tab reconnects.
Development restarts compile from scratch; production build caching is unchanged.
Aspire runs `npm ci` automatically, starts MySQL, injects connection strings
into both .NET apps, and supplies the API URL to Next.js as `API_BASE_URL`.
The API waits for MySQL readiness and initializes the shared monitoring schema;
the frontend waits for API health. The homepage displays the all-time Jerry no
reply summary, fetched server-side from the API.
The monitor runs continuously, replaying the archive from sequence zero on its
first run and then tailing live posts. On restart it resumes its MySQL progress.
The monitor logs `Listening to live Jetstream after sequence ...` when archive
replay finishes and live monitoring starts. Until then, historical counts can
be incomplete. Use Ctrl+C in the launching terminal to stop the application.

Next.js calls the
API server-side, so no browser CORS
configuration or database credentials in client code are needed.

### Processing activity

The homepage shows Jetstream historical replay/live monitoring, the
manual parent-URI repair status, and the independent continuous
handle updater in the processing **details** dialog, independently of chart refreshes. The compact
Jetstream summary is unchanged; standalone heartbeat timestamps are shown only in details.
Manual repair is explicitly labeled as operator-initiated, with its last recorded
outcome retained; its heartbeat is shown only for an active or interrupted run,
not for a finished repair that is no longer expected to send heartbeats.
The uncached
`GET /statistics/processing-status` endpoint (and the browser's same-origin
`/api/statistics/processing-status` proxy) reports recorded phases, UTC start,
phase-change, heartbeat and finish times, the last checkpoint write time, and
an optional approximate archive duration based on recent forward progress
(see [Approximate archive time remaining](#approximate-archive-time-remaining)).
It does not expose run ownership tokens, checkpoint JSON, credentials, or an
invented historical completion percentage.

The optional `monitor.archiveReplay` diagnostic reports `noProgressSince`,
`lastProgressAt`, `stalledSince`, `consecutiveGenerationMismatches`, and
`nextRetryAt`, independently of worker heartbeat and phase. The homepage explicitly
shows **Archive stalled**, elapsed stall/no-progress durations, mismatch count,
last successful processing/progress, and the next scheduled retry. A fresh
heartbeat proves worker liveness, **not** archive advancement. Stale or stopped
workers show the **last recorded** stall without asserting current liveness.

Workers record activity only after owning their separate resource advisory
locks. `ProcessingActivity` is initialized idempotently by the API or workers,
with shared schema initialization serialized independently of resource locks.
Run IDs fence all subsequent writes so a previous process cannot stop or revive
a newer owner's status. Checkpoints are **not** heartbeats.

An independent, awaited task writes a heartbeat every **15 seconds**, even
during archive quota/network waits, parent-URI rate-limit/retry waits, handle request
pacing/rate-limit waits, and idle live monitoring or handle polling.
Heartbeats use separate pooled connections, verify the resource
lock is still owned, and never share the replay/backfill/updater connection. Requests
are serial within the heartbeat loop and bounded to five seconds. Heartbeat
errors are logged and do not advance the timestamp or discard cursor progress.
A lost database connection requires a new lock acquisition; the old run stops
heartbeating during reconnect waits.

Active phases (`archive`, `live`, `backfill-running`, `retrying`,
`handle-refresh-idle`, `handle-refresh-running`, `handle-refresh-waiting`) become
**stale**, not running, when the last successful heartbeat is **60 seconds**
old. Stale means activity is unknown, not a confirmed crash. Graceful cancellation
records `stopped`; normal backfill exhaustion records `completed`; unrecoverable
attempt errors record `failure`. Database reconnect attempts record `retrying`
when possible. If even the final status write fails, it is logged and freshness
expires naturally. Terminal phases remain terminal rather than becoming stale.
No recorded run means `not-started` / unknown, even with existing checkpoints
or a fully resolved legacy queue.
Already-running older worker builds do not publish this status; they remain
unknown until started normally with the updated build. Deploy/restart the API
and workers through your usual process; the website does not restart them.

Parent-URI counts cover **all Hits**, not just right-Jerry replies: pending
means unattempted (status 0); retryable means status 3, with a separate due count;
resolved (1) includes new hits with known parent URIs; unavailable (2) is terminal
and not retried. No outstanding rows describes the queue, not proof that a
backfill ever ran. A completed run does not imply future rows cannot arrive.

The browser polls **only status**, every **30 seconds while visible** (after
the preceding request completes), refreshes immediately when revisible, and
cancels requests on hide/unmount. Under normal response times an abnormal stop
is detected within about **90 seconds** of the last heartbeat (60-second TTL
plus up to 30 seconds until the next poll). Slow requests, unavailable databases,
and hidden tabs can delay observation; fetch errors are explicitly shown and
retained active snapshots age into stale locally. The existing manual statistics
Refresh still has its **150-second cooldown**, refreshes server-provided status
too, and is not invoked by heartbeat polling.

MySQL data is retained in the explicitly named Docker volume
`jerrychart-mysql-data` between runs, independent of checkout/worktree paths.
Checkouts using the same Docker engine share this database; run only one
JerryChart orchestration against it at a time. Existing path-derived volumes
must be copied while MySQL is stopped before switching to this name; otherwise
Docker creates an empty database volume. Preserve the original volume until the
migration has been verified. Integration tests continue to use isolated,
ephemeral storage rather than this development volume. The
`mysql-password` secret parameter supplies the container's root password. Aspire
includes that password in the connection strings supplied to both .NET apps;
do not commit credentials. For an existing initialized volume, configure its
current password: changing the parameter does not change MySQL's stored password.
Rotate the database password explicitly before changing the parameter; do not
delete the volume to change a password, as it contains hits and replay progress.
The shared schema removes the obsolete `notes` table at startup; hits, actors,
refresh jobs, and replay checkpoints are preserved.

AppHost starts MySQL with `--skip-log-bin` because this local database does not
use replication or binary-log-based point-in-time recovery. InnoDB redo logging
and crash recovery remain enabled. This takes effect on the next container
restart and does not purge existing binary logs. Before restarting an existing
database, use `SHOW BINARY LOG STATUS;` and
`PURGE BINARY LOGS TO '<current File value>';` to safely remove older logs while
binary logging is still enabled; never delete MySQL log files directly.

For an HTTP-only dashboard, use either:

```powershell
aspire run --apphost JerryChart.AppHost\JerryChart.AppHost.csproj --launch-profile http
# Or:
dotnet run --project JerryChart.AppHost --launch-profile http
```

The API and Next.js use HTTP locally; this is a
development scaffold without authentication. Add authentication, least-privilege
database users, a reviewed migration/deployment process, and deployment HTTPS
before exposing it publicly.

### Common startup problems

| Symptom | Check |
| --- | --- |
| Missing parameter / archive key | Set `Parameters:jetstream-api-key` on **JerryChart.AppHost**, not on the API or monitor project. |
| MySQL access denied after changing the password | A persisted volume retains its original password; changing the secret does not rotate it. Restore the correct secret or rotate the database password explicitly. |
| Container startup fails | Start Docker, confirm `docker info` succeeds, select Linux containers, and check access to the `mysql:8.4` image. |
| HTTPS certificate error | Trust the development certificate or use the `http` launch profile. |
| Only a few users or replies appear | Check monitor logs for ongoing archive replay, retries, or quota waits; the website shows recorded data, not archive completion. |

## Jetstream monitor

Monitor diagnostics use compile-time `LoggerMessage` source generation, with
stable event IDs and structured fields for sequences, reply identities, and
retry delays.

The monitor registers the SDK's Jetstream, AT Protocol HTTP client, and PLC
directory metrics using `AddAtProtoJetstreamMetrics()`,
`AddAtProtoHttpClientMetrics()`, and `AddAtProtoDirectoryMetrics()`, exporting
measurements through the shared OpenTelemetry configuration to the Aspire
dashboard. Each meter produces measurements when its corresponding SDK
component is used.

The monitor uses `idunno.AtProto` and `idunno.Bluesky`
**9.0.2** from nuget.org. This version preserves live interruption causes and applies bounded backpressure when the
stream consumer falls behind.
It replays `app.bsky.feed.post` commits for all authors and consumes post commits
and identity events in the live tail. A hit must be a reply and
contain the whole words `Jerry` and `no`, case-insensitively, separated by
whitespace and/or Unicode punctuation. Examples: `Jerry no`, `JERRY, NO!`,
`Jerry...no`. `Jerryno`, `Jerry nobody`, and `Jerry says no` do not match.
Create, update, and sync-backfill records can produce hits; deletes do not
remove historical hits. Malformed matching records are logged and skipped,
never given an invented creation date or author.

`JerryChart.Monitor\Schema.sql` is embedded in the shared data library and applied
idempotently by the API and monitor at startup. The API does not acquire the
monitor's replay cursor lock:

| Table | Contents |
| --- | --- |
| `Actor` | `Did` primary key, nullable `Handle`, `UpdatedAt` initialized on creation and refreshed when handle data is written |
| `ActorRefresh` | One durable refresh job per tracked DID, revision for race-safe invalidation, indexed next-attempt time |
| `MonitorSchemaMigration` | Durable markers for one-time monitor data migrations |
| `Hits` | `CreatedAt` (UTC), `AtUri`, `AuthorDid`, `ParentAuthorDid`, nullable `ParentAtUri` and its hash; indexed durable parent-URI backfill status |
| `JetstreamReplayProgress` | Complete archive checkpoint or live sequence, service, fallback starting sequence, and update time |
| `ProcessingActivity` | Separate monitor/backfill/handle-updater run ownership, recorded phase, UTC heartbeat and lifecycle timestamps |
| `ArchiveReplayActivity` | Ownership-fenced archive progress, generation-stall timestamps, consecutive mismatch count, and scheduled retry time; never used to alter the replay checkpoint |
| `StatisticsUpdate` | UTC ingestion time and AT URI of the last new hit replying directly to Jerry Chen, committed atomically with that hit |

The last-detected timestamp and reply preview only describe replies whose
immediate parent author is Jerry Chen. Other matching replies still contribute
to the total and wrong-Jerry counts without advancing this timestamp. The API
verifies that the stored URI belongs to a retained right-Jerry hit, so legacy
timestamps for other accounts, missing replies, and timestamps without an
identifiable reply are reported as unknown. Historical per-hit ingestion times
were not retained; the next new right-Jerry reply establishes a known timestamp
instead of substituting a post's creation time or the upgrade time.

`ParentAuthorDid` and the immediate parent's full AT URI come from
`reply.parent.uri`, not the thread root. The parent URI is stored with a SHA-256
index so hits can be grouped by parent post without indexing the full 8192-byte URI.
Hits are unique by the SHA-256 hash of their full AT URI (stored alongside the
URI), allowing full-length AT URIs without MySQL's index-length limitation.
Each hit transaction inserts missing `Actor` rows for both author DIDs before
inserting the hit. Existing actors and their identity metadata are left unchanged,
including on replay. Unknown handles remain null. A one-time transactional
migration seeds missing actors from existing hits and seeds missing refresh jobs
without resetting existing jobs or rescanning historical hits on every reconnect.
`UpdatedAt` starts at row creation time and is refreshed when handle data is
written (including a successful lookup returning the same handle, or clearing
an obsolete handle). Duplicate hits do not change it.
Replays preserve the first hit for each URI. Hits are committed before advancing
progress; a crash between those writes causes safe, idempotent redelivery.
Archive checkpoints retain the sealed tip, request fingerprint, segment checksum,
block index, and byte offset. Live cursors advance only after processing succeeds.
A database advisory lock prevents multiple monitors from overwriting one cursor.
The monitor refuses to reuse progress from a different Jetstream service.

To enforce monitor-controlled reconnect delays, it composes the SDK's
`SnapshotAsync` and `StreamAsync` rather than `ReplayAsync`'s fixed-delay retries.
The archive client handles advertised bandwidth quotas and HTTP 429
`Retry-After` instructions; those server-directed waits are not shortened to
the reconnect cap. Archive requests are sequential, and live consumption uses
one parser with bounded buffering. Processing status reports `live-connecting`
until the stream yields its first live event; `live` therefore means the stream
has delivered data, not merely that connection was attempted. An expired live
cursor returns to the archive after the last durably processed sequence, rather
than jumping to the live tip.

Live progress is checkpointed after 1,000 newly processed events or five seconds,
whichever comes first, checked when an event finishes processing. Matching reply
transactions and actor invalidations complete before their sequence can be saved.
Idle streams do not trigger a timer-driven checkpoint. Shutdown, interruption,
or processing/persistence failure leaves the unsaved tail for replay from the
last durable cursor; hits remain deduplicated and redelivery does not advance the
last-new-hit timestamp. Archive checkpoint behavior is unchanged. A recent
checkpoint timestamp proves persistence activity, not that ingestion is caught
up to wall-clock time; `live` can include retained-event catch-up.
The processing summary and details distinguish catch-up from near-real-time
ingestion using the stream timestamp saved alongside the live cursor, not a
post's creation time. More than 60 seconds of event-time lag is labelled
"Catching up via live stream"; at most 60 seconds is labelled "Listening near
real time". Missing legacy timestamps or future timestamps leave lag unknown.
The browser ages this observation between polls and still gives stale
heartbeats precedence. No database schema migration is needed; older checkpoints
remain readable and acquire the optional timestamp at the next live checkpoint.
Live retry backoff resets only after a checkpoint is successfully persisted,
not when replayed events are processed within an unsaved batch.

Live stream completion or transport interruption logs a warning identifying
JerryChart as the owner of reconnection from durable progress; SDK-managed live
reconnects are deliberately disabled. The underlying exception and stack trace
are retained at Debug level. Processing failures, malformed events, and server
refusals retain Error-level diagnostics. Retry logs include the consecutive
monitor failure count, which continues past the backoff cap and resets on
successful live checkpoint persistence or archive event processing. The Information-level message
`Live Jetstream resumed; receiving events.` is emitted once per connection on
its first sequenced event, not when the connection attempt starts.

The Jetstream SDK uses the host's logger factory, so its WebSocket close status
and description, receive-loop errors, and server notices reach console and
OpenTelemetry logs under `idunno.AtProto.Jetstream.AtProtoJetstream`. Normal host
log-level filtering applies; enable Debug for that category when connection-state
details are needed. This does not enable SDK-managed reconnects or replace its
SSRF-protected, SDK-owned HTTP transport.

The snapshot's `onArchiveError` callback explicitly skips invalid records when
a sequence is available, or invalid blocks when decoding fails before rows are
available. Each skip logs a warning with the exception and, for records, its
sequence. Skips intentionally omit data from statistics, allowing replay and
durable checkpointing to continue rather than repeatedly failing on the same
input. Invalid frame lengths, truncated downloads, and transport failures still
fail the attempt and use the normal reconnect/retry policy.

Failures are logged and retried indefinitely using nominal delays of **1, 5, 15,
30, 90, 150, then 300 seconds**. Each delay has bounded ±20% jitter to spread
reconnects across instances, with an absolute 300-second cap. Successfully
processed events reset the schedule. Database outages and server refusals are
retried too. Authentication/configuration faults require operator correction,
but do not make an already-running monitor give up. Ctrl+C or Aspire shutdown
cancels replay, quota waits, and reconnect waits.

### API metrics

Select **api -> Metrics** in Aspire for the `JerryChart.Api` meter, alongside
the existing HTTP and runtime metrics.

| Instrument | Kind | Meaning |
| --- | --- | --- |
| `jerrychart.api.statistics.query.duration.seconds` | Histogram | Report query time, including connection acquisition and result materialization, but excluding JSON serialization; tagged by bounded `report` |
| `jerrychart.api.statistics.query.errors` | Counter | Query failures tagged by `report` and bounded `error.type`; normal request/shutdown cancellation is excluded |
| `jerrychart.api.statistics.result.items` | Histogram | Actual list report size, including empty lists; recorded only for successful list queries |
| `jerrychart.api.statistics.data.age.seconds` | Gauge | Age of the monitor's last durable checkpoint, sampled immediately on API host startup and every 30 seconds |

Duration includes failed and canceled attempts. The freshness sampler uses a
small timestamp-only MySQL query, also measured under `report=CheckpointFreshness`;
it does not scan Hits or perform database work in a metric collection callback.
Missing checkpoints emit no age, not a misleading zero. Failed samples log a
warning and retry on the next interval without recording an age. Dashboards may
retain their last displayed value; check its measurement time if sampling fails.
Future checkpoint timestamps caused by clock skew are clamped to zero age.
Checkpoint age is not time since the last matching reply, nor a worker heartbeat;
it can rise during archive downloads or waits even while the monitor is alive.

These instruments use the same source generator and bounded typed tags as the
monitor. The gauge attribute is currently experimental in telemetry abstractions
10.10.0, so only that declaration has a scoped `EXTEXP0003` suppression.
No SQL text, identifiers, or exception messages are included in tags.

### Monitor metrics

The monitor's AppView clients use `idunno.Security.Ssrf`'s
`SsrfSocketsHttpHandlerFactory`. Jetstream uses its SDK-owned client, which
already uses the same SSRF handler. The SDK uses the same
protected HTTP client for archive requests and as the live WebSocket handshake
invoker. Default unsafe-address checks remain enabled, automatic redirects are
disabled. AppView connections have a 10-second connect timeout; Jetstream
retains SDK timeout defaults. No loopback,
private-network, or proxy bypass is configured. AppView's existing 30-second
request timeout and 4 MiB response limit are preserved; SDK client defaults
are retained by the SDK-owned client.
This protection applies to external monitor traffic, not MySQL, Aspire health
probes, or telemetry export. Intentionally configuring a local/private Jetstream
endpoint will be rejected rather than weakening the block list.

The installed SDK permits cross-origin archive HTTP 307/308 redirects only when
it owns the client. Supplying an external `IHttpClientFactory` rejects the archive's
HTTPS CDN redirect with "The archive returned an invalid download redirect."
Keep the SDK-owned client so it manually validates redirects and applies SSRF
checks to the destination, without enabling automatic redirects or allowing
unsafe addresses. The temporary redirect diagnostic handler was removed with
the external factory; the owned client has no handler-injection hook. Signed
download URLs must not be logged.

Both the normal monitor and manual backfill host subscribe to the
`idunno.Security.Ssrf` meter via `AddSsrfHandlerMetrics()`. In Aspire's monitor
Metrics view, look for `idunno.security.ssrf.blocked.requests.total`,
`idunno.security.ssrf.unsafe.uri.total`, and
`idunno.security.ssrf.unsafe.ip_address.total`. These counters record blocked
requests and unsafe destinations; series appear when the corresponding detection
occurs, not merely when a safe request succeeds.

The monitor exports the `JerryChart.Monitor` meter through the existing
OpenTelemetry pipeline to Aspire. Counters and histograms are generated at compile time
with `Microsoft.Extensions.Telemetry.Abstractions`, using strongly typed tag
structs and bounded enum values, not hand-built tag dictionaries. In the Aspire
dashboard, select the **monitor** resource's Metrics view and the `jerrychart.*`
instruments. Measurements appear after the corresponding activity occurs.

| Instrument | Kind | Tags / meaning |
| --- | --- | --- |
| `jerrychart.jetstream.events.processed` | Counter | `source` (Archive/Live), `event.kind` (Commit/Identity/etc.); successfully handled event deliveries |
| `jerrychart.jetstream.processing.duration.seconds` | Histogram | Same event tags; handler time, including live cursor persistence, excluding download/quota waits |
| `jerrychart.monitor.errors` | Counter | `operation`, `error.type`; retry failures, archive record/block skips, malformed replies, and terminal backfill failures |
| `jerrychart.monitor.retries` | Counter | Same error tags; retries scheduled for Jetstream, backfill database/requests, and actor refresh |
| `jerrychart.monitor.retry.delay.seconds` | Histogram | Same error tags; selected backoff/server delay, not actual sleep duration |
| `jerrychart.backfill.invocations` | Counter | `trigger` (Manual), `outcome` (Started/Completed/Canceled/Failed) |
| `jerrychart.backfill.duration.seconds` | Histogram | Trigger and terminal outcome; complete invocation time, including retry/cooldown waits |
| `jerrychart.backfill.posts` | Counter | `trigger`, `result` (Resolved/Unavailable); results counted after their database transaction commits |
| `jerrychart.archive.stalled` | Gauge | 1 when a generation stall has been declared, otherwise 0; not a heartbeat |
| `jerrychart.archive.generation_mismatches.consecutive` | Gauge | Consecutive precisely recognized SDK generation mismatches |
| `jerrychart.archive.stall.duration.seconds` | Gauge | Elapsed time since stall declaration, or 0 when not stalled |
| `jerrychart.archive.no_progress.seconds` | Gauge | Time without successful processing or durable forward progress (observation age before first progress) |
| `jerrychart.archive.retry.remaining.seconds` | Gauge | Seconds until the scheduled retry, or 0 when due / no retry scheduled |

Counters are process-lifetime totals exported repeatedly as time series, not
durable database totals. Use the dashboard's time-series view to observe changes
over time; in a rate-capable metrics backend, calculate throughput from counter
deltas per second, accounting for process resets. There is no separately
sampled rate gauge or timer that could race with event counting.

Event deliveries include replayed duplicates, nonmatching posts, deletes, and
malformed records that the application intentionally handles by logging and
skipping. They do **not** mean unique posts, matching hits, or remaining archive
work. Failed handling is not counted, and live cursor duplicates rejected before
handling are excluded. Archive event handling and checkpoint persistence remain
separate; a later checkpoint failure can cause already-counted deliveries to
be processed again.

Filter backfill invocations to `outcome=Started` to count runs; each started run
also records one terminal outcome, so summing all outcomes doubles the run
count. Pre-canceled invocations do not start runs; a competing manual
invocation reports failure if the database lock is already owned.
Error categories distinguish known Jetstream errors such as CursorTooOld,
UnknownZstdDictionary, and InvalidRequest; unrecognized server error names
remain Jetstream. Normal shutdown cancellation is not an error.
Metrics count observations at instrumented error boundaries, not globally
unique exception objects. Warning/error logs retain diagnostic detail;
per-event archive/live debug logs are removed. Tags never include DID, AT URI,
sequence, exception message, URL, or credentials.

Durations and delays are explicitly seconds-valued, with appropriate histogram
buckets. Instrument names include `.seconds` because the generator's Unit
property is currently experimental; no experimental API suppression is needed.
The manual backfill command registers the same meter and exports through OTLP
when the usual exporter environment variables are supplied.

### Approximate archive time remaining

The **Jetstream section of the detailed processing-status dialog** also shows
`Replay throughput (window average): X events/s (Y µs/event)` when available.
This uses actual events delivered by archive enumeration, never sequence distance,
matching replies, or an assumed historical rate. The window is the entire current
uninterrupted replay attempt, starting immediately before enumeration, with a
two-minute warm-up. A monotonic clock includes planning, downloads, decompression,
parsing, processing, checkpoint writes, and active quota/network waits. The
µs/event value is the reciprocal amortized average, **not individual-event latency**.
Only events yielded by the filtered SDK enumeration count; filtered-out/skipped
records do not, and redeliveries count again. Long-running attempts smooth recent
rate changes; this is not an instantaneous or rolling-window rate.

The optional `monitor.archiveThroughput` includes the delivered count, elapsed
window seconds, UTC window start/measurement times, and the derived rates. It is
refreshed through the existing 15-second status heartbeat and checkpoint writes,
not per-event database writes. Heartbeat updates touch only this diagnostic JSON,
not the SDK checkpoint, request fingerprint, or checkpoint update timestamp.
Retries start a new window. The API/browser omit measurements during retry/live
phases, stalls, stale heartbeats, previous attempts, or at 60 seconds of measurement
age; the monitor also omits them after ten minutes without a delivery. Shorter
active waits keep extending the denominator even without new deliveries.
Older checkpoints and API snapshots lacking this optional field remain valid.

The processing status shows approximate time remaining for the **pinned archive
snapshot**, not the continually moving live stream. The monitor samples forward
sequence progress as events are processed, using up to ten minutes of
history and requiring at least two minutes of samples. Remaining sequence
distance divided by recent sequence advancement per second gives the estimate.
Sequence distance is a proxy for work, **not a count of remaining events**:
segment density, download speed, bandwidth quotas, and replanning can change
the actual duration substantially.

Each replay attempt builds a fresh rate window. A persisted high-water sequence
excludes redelivery after recovery, and ten minutes without forward progress resets
the window. Repeated checkpoint callbacks retain a still-fresh estimate without
refreshing its measurement time. The optional estimate and high-water mark are saved alongside the
checkpoint without modifying the SDK checkpoint. Old checkpoints remain valid.
The API and browser suppress estimates during retries, live monitoring, stale
heartbeats, or after ten minutes without a fresh measurement. Download and quota
waits within the window count toward elapsed processing time, so ordinary
two-minute batch gaps neither reset warm-up nor inflate throughput. Until enough forward
progress has been observed, the UI omits the estimate. No additional Bluesky
requests are made, and no ETA is inferred from heartbeat or hit counts.

### Archive ETag and segment-generation recovery

An archive segment download can fail with an ETag mismatch or with
`The archive server did not resume the expected segment generation.` These
`InvalidDataException` failures escape the snapshot enumeration; they are **not**
delivered to `onArchiveError`. Skipping records or blocks is therefore not a
recovery mechanism for a changed segment generation.

The monitor follows the recovery approach documented in upstream
[issue #608](https://github.com/blowdart/idunno.Bluesky/issues/608) and
[PR #609](https://github.com/blowdart/idunno.Bluesky/pull/609):

1. Let the failed enumeration unwind and log the exception, then wait using the
   cancellable backoff above.
2. Reload the latest **durably saved** `MonitorProgress` from MySQL and start a
   **new `SnapshotAsync` enumeration**. Reconstruct the same request: starting
   sequence, collections, and event kinds remain unchanged for that snapshot.
3. Pass the **entire saved `SnapshotCheckpoint` unchanged**. It retains the
   pinned sealed tip, request fingerprint, planning/replay cursors, segment
   identity/checksum, block index, byte offset, and live cursor information.
   Fresh planning can observe a changed generation and restart the affected
   segment. Never substitute a checksum, combine a new checksum with an old
   offset, clear the checkpoint, or advance the cursor to bypass a mismatch.
4. Process redelivered events idempotently. Hit transactions commit before
   checkpoint advancement, and the checkpoint callback completes its database
   write before publishing the new in-memory progress. A crash or segment
   restart can repeat events without adding duplicate hits or changing the
   last-new-hit timestamp.

`JetstreamMonitor.ReplayAsync` implements the reload/new-enumeration boundary;
`MonitorStore.SaveProgress` persists the full checkpoint synchronously because
the SDK checkpoint callback is synchronous. The inner retry loop keeps cursor
ownership while reconnecting to Jetstream; database failures escape to the outer
loop, which disposes the connection and reacquires ownership on a new attempt.
This implementation creates a new SDK client per replay attempt, but recovery
requires a new enumeration, **not a process restart or necessarily a new client**.

PR #609 changes documentation and sample code, not SDK runtime behavior:
upgrading the package alone does not introduce automatic ETag recovery. Its
sample narrowly classifies generation-mismatch exceptions by message and permits
five retries after the initial attempt, with a fixed 30-second delay and a
run-wide budget. JerryChart deliberately differs: `RetryLoop.IsRetryable`
includes **all `InvalidDataException` failures** and other listed transport,
database, and operational exceptions, retries indefinitely, and resets its
consecutive-failure backoff after a successfully processed event. This is a
service policy, not a recommendation to retry every data/configuration error
in other applications; permanent faults need operator correction. No dependency
on those ETag exception messages is used for retry classification here.

Visibility does narrowly recognize the SDK's exact resume-generation message
and its structured `Archive download ETag mismatch for segment '…'` diagnostic.
Only these `InvalidDataException` messages receive the bounded
`ArchiveGenerationMismatch` error category; other invalid-data failures retain
their existing category and full exception logging. The first mismatch in a
consecutive run retains its full trace; repeated mismatches emit concise
count/delay warnings. This does **not** change retry eligibility or delay.

After **at least three consecutive generation mismatches** and **five minutes
without successful event handling or durable forward checkpoint progress**,
the monitor declares an archive stall and emits a single warning transition.
Heartbeat sampling also detects the time threshold while a retry is waiting.
Replanning, a new SDK client, an unchanged checkpoint write, a checksum change,
or a different failure does not clear a declared stall. An unrelated failure
resets the consecutive mismatch count, not the stall. Successful event processing
or forward durable checkpoint advancement clears it and emits one recovery
transition. Durable progress excludes metadata-only or rewound checkpoint changes;
checkpoint writes do not reset the existing event-based retry schedule.

These diagnostics are written on retries, attempt starts, recovery, and the
15-second heartbeat cadence using separate pooled connections. Diagnostic-write
failures are logged without changing recovery; a heartbeat write remains
independent. Stalls survive monitor ownership/reconnect and process restarts via
the diagnostic row. Checkpoint-only recovery is published by the next heartbeat;
terminal status also flushes diagnostics and clears the scheduled retry timestamp
without clearing a stall. Gauge collection reads only the in-memory tracker and never
queries MySQL. All five gauges have no tags and describe last-observed processing,
not worker liveness; consult the independent heartbeat for freshness.

A fresh plan is an opportunity to recover, not a guarantee. Repeated mismatches
can mean archive planning metadata and segment responses remain inconsistent,
including at the server or CDN. Inspect the logged segment, expected/actual
ETags, and subsequent event/checkpoint progress; preserve the saved checkpoint
while investigating rather than editing it or repeatedly restarting the process.
An offset-zero header request can validate the segment generation even when the
saved resume offset is nonzero, so that request alone does not imply lost progress.
The `retrying` phase and a fresh heartbeat mean the worker is alive and waiting,
not that events are advancing; archive-event logs and checkpoint updates show
actual progress. Explicit record/block skips remain a separate, logged
**data-loss policy**, so recovery does not guarantee complete historical coverage.

Enable `Logging__LogLevel__JerryChart.Monitor=Debug` on the monitor to log each
event's sequence and kind, labeled as archive or live processing. An information
message announces the live subscription's starting cursor. Per-event debug
logging can generate substantial output during replay. AppHost enables this
category at Debug level; standalone execution retains the default Information level.

### Actor handles and API limits

The processing details dialog groups **Handle refresh** after **Jetstream processing**
and before **Manual parent-URI repair** and the status refresh note. The API's `handleRefresh` object reports recorded
activity, `pending` (all recurring scheduled refresh rows), `due`, and `nextDueAt`
(earliest queued eligibility, null for an empty queue). Future daily/retry refreshes
remain scheduled even for resolved accounts: these counts are not unresolved-account
counts, completed work, or evidence of liveness. No actor identifiers are exposed.

The updater records activity only after acquiring its `:actor-handles` database
lock. It reuses the existing idempotent `ProcessingActivity` schema and run-ID fencing;
no schema migration or changes to refresh eligibility/revision checks are needed.
Its independent 15-second heartbeat continues while idle and during request pacing
or server-directed rate-limit waits. These waits use `handle-refresh-waiting`;
lookups and writes use `handle-refresh-running`, and empty due batches use
`handle-refresh-idle`. Cancellation records `stopped`; unexpected terminal errors
record `failure`. Retryable failures record `retrying` without an invented finish,
release the lock connection, and retain the existing reconnect backoff: the old
heartbeat stops during that wait and ages into stale until a new owner starts.
An idle continuous worker does **not** record `completed` or a finish timestamp.
Visibility-write failures are logged without changing actor resolution or retries.
Older API snapshots without `handleRefresh` display unknown handle activity,
not queue-derived liveness.

A hosted background worker populates handles from the unauthenticated public
AppView's `app.bsky.actor.getProfiles` endpoint. It batches up to 25 distinct DIDs,
allows only one HTTP request at a time, and waits at least five seconds between
requests: at most 12 requests per minute from one updater. This is conservative
local pacing, not a guarantee against shared-IP quotas or future service limits.
It honors `Retry-After` (seconds or date), and `RateLimit-Reset` when
`RateLimit-Remaining` is zero. A 429 without a longer server-directed wait pauses
all lookups for at least five minutes. Server waits are never shortened to the
monitor's five-minute reconnect cap.

The updater initializes the shared schema before reading its queue, independently
of API or replay startup order. The MySQL queue survives restarts, coalesces repeated notifications by DID, and
is protected by a dedicated updater lock. Successful lookups are refreshed daily.
For missing profiles and `handle.invalid`, the updater queries
`com.atproto.sync.getRepoStatus` on `https://bsky.network`, through the protected
client, with separate five-second pacing and server-directed cooldowns. The
result describes this relay's hosting/moderation state, not necessarily the PDS
or AppView's policy. Confirmed deleted, suspended, deactivated, taken-down, and
otherwise inactive accounts are rechecked daily, not put into the 15-minute
missing-handle retry cycle. Desynchronized and throttled repositories are
rechecked after 15 minutes. Active-but-unresolved accounts, `RepoNotFound`, and
unknown profiles also retry after 15 minutes; absence is never inferred as deletion.
Transport and API failures retain logged backoff.
Statuses are stored separately from nullable real handles and exposed in author
reports. Unresolved authors display Deleted, Suspended, Deactivated, Taken down,
Desynchronized, Throttled, Inactive, or Unresolved as appropriate, without an
`@` prefix, profile link, or hover lookup; the DID remains visible. Successfully
resolved handles take precedence over status placeholders.
Reports must support a temporarily unknown handle and always retain the DID.
Handles are AppView-provided, not independently verified against DID documents.
The monitor keeps SDK `AtUri`, `Did`, and `Handle` types internally, converting
to strings only at SQL and HTTP boundaries. Profile lookup retains its custom
HTTP, pacing, and JSON-validation implementation.

Live identity and account events invalidate only actors already tracked, clear
obsolete handles and cached statuses, and schedule a refresh without performing HTTP calls in the stream.
Revision checks prevent an in-flight lookup from overwriting a later invalidation.
Identity events are best-effort signals, not trusted handle values. Archive
requests remain commits-only so existing archive checkpoints stay compatible;
daily refresh covers identity changes missed during archive replay or outages.
Replay continues independently while the API is unavailable.

For standalone monitoring, configure `ConnectionStrings__jerrychart` and
`Jetstream__ApiKey` (or `_JetstreamApiKey`), then run:

```powershell
dotnet run --project JerryChart.Monitor
```

The default host is configured in `JerryChart.Monitor/appsettings.json`.
All commands load the output-directory `appsettings.json` as a required,
lowest-priority baseline, so launching the executable from another working
directory retains its defaults. Working-directory settings, environment
variables, and host command-line configuration (when supplied to the builder)
retain their higher priority. The configuration scope owns and disposes its
physical file provider.
`Jetstream__Host` optionally selects a different WSS v2 host (default:
`wss://jetstream.us-west.bsky.network`). A host change is incompatible with
existing cursors; do not change it without deliberately starting a new replay.
Missing credentials or an invalid host are startup configuration errors
(exit code 2). Commands and help are parsed by System.CommandLine. No command
defaults to `run`; `run` can also be supplied explicitly. `--help` requires
neither MySQL nor a key.

### One-off operator commands

These commands require `ConnectionStrings__jerrychart` pointing at an existing,
initialized JerryChart database. They run once and exit without starting
Jetstream, the handle updater, or an HTTP listener; no archive API key is needed.
Read-only jobs do not initialize/migrate the schema or change replay checkpoints.

```powershell
dotnet run --project JerryChart.Monitor -- audit-thread "https://bsky.app/profile/did:plc:vc7f4oafdgxsihk4cry2xpze/post/3lpatv6oelk22"
dotnet run --project JerryChart.Monitor -- audit-thread "at://did:plc:vc7f4oafdgxsihk4cry2xpze/app.bsky.feed.post/3lpatv6oelk22"
dotnet run --project JerryChart.Monitor -- refresh-actor "did:plc:vc7f4oafdgxsihk4cry2xpze"
dotnet run --project JerryChart.Monitor -- check-consistency
dotnet run --project JerryChart.Monitor -- replay-status
```

`audit-thread` accepts HTTPS `bsky.app` or `bluesky.app` post links with a DID or
handle, and post `at://` URIs with either authority. Handles are resolved through
the fixed, SSRF-protected public AppView. Thread results discover candidate direct
replies, retaining URI candidates from blocked/not-found placeholders too;
`getPosts` independently verifies every stored or discovered reply URI in
batches of up to 25. A repeatable-read database snapshot is compared with current
public records, checking the phrase and immediate parent, deduplicated by URI.
The report separates confirmed stored matches, now-nonmatching/different-parent
records, unavailable/unverifiable records, excluded replies, unresolved database
parent metadata, and confirmed qualifying replies absent from the database.
Absence from a thread response does not imply deletion or public unavailability.
HTTP and malformed-response failures fail the command rather than reporting a
successful or complete audit. Observation timestamps are printed; public and
database observations are not atomic.

Discovery completeness is **not established**: the thread API is not exhaustive,
and there is no search, repository crawl, or archive replay in this command.
Zero discovered missing replies is not proof of completeness. Historical counts
retain matches subsequently edited or deleted; unavailable posts are not assumed
deleted. The website displays this retention caveat below the top-five posts.
The audit is read-only and never imports, repairs, or changes counts.

`refresh-actor` immediately resolves one already-tracked, non-excluded DID using
the same profile/relay clients and daily/unknown/inactive refresh intervals as
the background updater. It updates that actor's handle, account status and next
refresh time. Revision fencing prevents older updater responses from overwriting
the manual result, and identity invalidation or exclusion during the request
causes a visible conflict instead of saving stale data. Unknown/excluded actors
are not added. HTTP failures leave existing actor data and retry eligibility intact.

`check-consistency` prints counts of unresolved legacy/retry parent rows, invalid
URI/hash/status combinations, missing actor/refresh records, and data involving
excluded actors. It makes no repairs. Exit code **1** means one or more reported
counts are nonzero (including unresolved legacy rows, which may be expected);
**0** means all counts are zero.

`replay-status` prints the recorded phase and heartbeat freshness, checkpoint
update time, last durable progress, stall/retry state, resume/live/high-water
sequences, and archive segment/block/byte position when available. It does not
print service configuration or request fingerprints. Its reads may observe
concurrent monitor progress; they are diagnostics, not a replay-control operation.

All jobs report operational failures with exit code **1**, configuration errors
with **2**, and successful completion with **0**. An audit difference alone is
not an operational failure. Cancellation reports failure rather than a complete report.

### Manual parent-URI repair

Existing installations may explicitly run the one-off parent URI backfill:

```powershell
$env:ConnectionStrings__jerrychart = "<MySQL connection string>"
dotnet run --project JerryChart.Monitor -- backfill-parent-uris
```

New hits already include their immediate parent-post URIs. Repair is manual-only:
the normal monitor does not run parent-URI backfill at startup or on a daily schedule.
Use the command for pending legacy rows or to resume retryable work left by an
interrupted repair. It does not repeatedly retry terminal unavailable posts.

The command calls `ParentUriBackfillInvocation.RunAsync`, which creates
`ParentPostClient` and runs `ParentUriBackfiller` with a fresh disposable HTTP
client/rate limiter and a dedicated non-pooled MySQL connection.
`ParentUriBackfillStore` acquires the independent `:parent-uri-backfill` advisory
lock before starting durable activity status and its heartbeat. A competing
manual command fails visibly without overwriting the current owner's status.
Cancellation stops HTTP, retry and cooldown waits and awaits heartbeat cleanup.
An empty queue completes without a public network request.

In Aspire, run the same command as a separate process with the database
connection string from the dashboard. It does not require the Jetstream API key,
start Jetstream replay, change replay cursors, or start the actor updater.
Schema initialization adds nullable parent-URI fields and marks existing hits
unattempted; new hits include their parent URI directly. The explicit command
requests up to 25 hit posts at a time from the public AppView, verifies each
returned parent DID and post collection against the stored parent author, and
persists results in MySQL. Missing posts are recorded as unavailable and are
not retried on later invocations; AppView omission cannot distinguish deleted,
moderated, or otherwise inaccessible posts. Temporary network, HTTP 429, and
server errors are durably scheduled for retries at 1, 5, 15, 30, 90, 150, then
300 seconds indefinitely. Server-directed rate-limit cooldowns, including the
five-minute fallback for a 429 without a longer instruction, are also persisted.
Ctrl+C leaves unresolved work resumable. Malformed responses and identity
mismatches fail visibly without being treated as unavailable.
Backfill persistence is handled by a dedicated store, separate from HTTP
orchestration. Transient MySQL connection/query failures reconnect and reacquire
the dedicated advisory lock, then resume the durable queue. Database retries
use the same indefinite **1, 5, 15, 30, 90, 150, 300 seconds** nominal schedule,
with bounded ±20% jitter and an absolute 300-second cap; persisted batches reset
this database backoff. Authentication, invalid
configuration, malformed schema/data, and an already-owned backfill lock fail
visibly instead of being retried as temporary outages. Cancellation interrupts
database retry waits as well as HTTP/cooldown waits.
The internal named status enum preserves the database values: `Pending = 0`
(unattempted), `Resolved = 1`, `Unavailable = 2`, and `RetryPending = 3`;
only Pending and due RetryPending rows are selected by later invocations.

### Privacy exclusions

From the repository root, operators can permanently exclude an individual DID using the monitor CLI
(configure `ConnectionStrings__jerrychart` for the intended database first):

```powershell
dotnet run --project JerryChart.Monitor -- exclude-did did:plc:example
```

Replace `did:plc:example` with the actual account DID, not its handle. Rebuild and
restart the monitor with the exclusion-aware code before running this command.
For a published deployment, run the equivalent command from the monitor's
deployment directory:

```powershell
.\JerryChart.Monitor.exe exclude-did did:plc:example
```

This destructive command atomically deletes all stored replies authored by **or
addressed to** that DID, removes its cached handle/status and refresh job, and
stores the DID in a durable exclusion list to prevent re-ingestion. All reply
counts, rankings, parent-post reports, and monthly statistics reflect the
remaining records. There is no public exclusion endpoint or automatic unexclude
command. Access is controlled by shell access and database credentials, not an
application-level operator role. Keep those credentials server-side and restricted.
Retaining the excluded DID is necessary to honor the request on future
archive/live deliveries. Checkpoints are not reset, so other ingestion continues.
The command can run alongside an **updated** monitor; restart older monitor
instances before using it, as they do not enforce the block list. A successful
log confirms committed deletion; failures/cancellation must not be treated as
success. Refresh already-open pages to discard previously fetched reports.
This removes records from the active database, not previously downloaded reports,
old diagnostic logs, or any separately managed backups.

The frontend serves a privacy policy at `/privacy`, linked from its shared footer.
Short terms of use at `/terms` sit alongside it and cover accuracy, respectful
use, availability, and contact.
It describes public Bluesky metadata, historical retention, browser requests to
Bluesky, operational logging, and the privacy contact. Keep it current when data
collection, retention, hosting, or third-party integrations change.

## Native AOT readiness

The API, monitor, and their shared Data/ServiceDefaults libraries enable
`IsAotCompatible`, which turns on trimming and AOT analyzers. Both applications
disable reflection-based JSON serialization. The API registers `ApiJsonContext`
for every statistics response and problem-details response; monitor progress
uses `ReplayJsonContext`. Application logging uses compile-time
`LoggerMessage` generation, with CA1848 enabled for the API and monitor.

Analyzer-enabled Release builds and Windows x64 Native AOT publishes of both
applications pass without warnings, with warnings treated as errors:

```powershell
dotnet publish JerryChart.Api -c Release -r win-x64 -p:PublishAot=true -p:TrimmerSingleWarn=false -warnaserror
dotnet publish JerryChart.Monitor -c Release -r win-x64 -p:PublishAot=true -p:TrimmerSingleWarn=false -warnaserror
```

Use the target platform's native compiler toolchain (MSVC and the Windows SDK
on Windows). Native publishing is opt-in, not the default Aspire development
build.

AOT and trimming warnings are not suppressed. `IsAotCompatible` enables readiness analysis,
not a guarantee that every transitive dependency supports AOT; validate native
publishes when changing dependencies.

## API

Use the API endpoint from the dashboard (Aspire assigns endpoints at runtime).

| Method | Path | Result |
| --- | --- | --- |
| GET | `/statistics/reply-summary` | All-time `totalReplies`, `rightJerryReplies`, and `wrongJerryReplies` counts |
| GET | `/statistics/reply-flow` | No-store `{ summary, months }`: all reply totals and nonempty right-Jerry UTC creation months from one database snapshot, including retained future-dated replies |
| GET | `/statistics/last-updated` | `{ updatedAt, atUri }`: UTC ISO timestamp of the last new hit and its matching reply AT URI; either may be null when unavailable |
| GET | `/statistics/processing-status` | No-store monitor/backfill/handle-updater activity, heartbeat freshness, all-Hits parent-URI counts, and aggregate handle refresh schedule eligibility |
| GET | `/statistics/right-jerry/top-authors` | Up to ten authors: `did`, nullable current `handle`, and `replyCount` |
| GET | `/statistics/right-jerry/top-posts` | Up to five resolved correct-Jerry parent posts: `atUri` and recorded `replyCount`; count descending, parent URI ascending for ties |
| GET | `/statistics/right-jerry/authors` | Every author with matching replies to the correct Jerry, with `did`, nullable current `handle`, and `replyCount`; count descending, DID ascending for ties |
| GET | `/statistics/right-jerry/monthly-replies` | Exactly six chronological `{ month, replyCount }` entries; `month` is an ISO first-of-month date |
| GET | `/statistics/right-jerry/all-time-monthly-replies` | Monthly right-Jerry counts from the first recorded eligible reply through the current UTC month; empty array if none |
| GET | `/health` | Readiness in every environment, including MySQL connectivity |
| GET | `/alive` | Liveness in every environment; only checks tagged `live` |

Unexpected request failures
are logged and returned as problem details rather than successful empty results.

### Container probes (API and monitor)

Both processes expose **`GET /alive`** and **`GET /health`** in Production as
well as Development. Shared `MapDefaultEndpoints` returns only the plain
health status (`Healthy`, `Degraded`, or `Unhealthy`), never individual check
names, database configuration, exceptions, or secrets. A healthy probe returns
HTTP 200; an unhealthy probe returns HTTP 503. Keep these unauthenticated probe
listeners on trusted/internal networks rather than exposing them publicly.

The **API** uses its ASP.NET Core URL configuration and existing Aspire HTTP
endpoint. `/alive` checks process responsiveness; `/health` also checks the
MySQL dependency registered by `AddJerryChartDatabase`. Shared schema
initialization finishes before the API starts accepting HTTP traffic.

The normal **monitor** now hosts a lightweight ASP.NET Core listener in the
same process/DI container, using `MonitorWebHostBuilder` to retain
application-directory baseline settings and working-directory/environment/CLI
configuration precedence. Its default address is **`http://localhost:8081`**,
separate from the API. Set `ASPNETCORE_URLS=http://0.0.0.0:8081` inside Docker to
allow container-network access; standard `ASPNETCORE_HTTP_PORTS`/
`ASPNETCORE_HTTPS_PORTS` settings are also respected when no explicit URL is
configured. Aspire declares an internal monitor HTTP endpoint on target port
8081 and probes `/health`; it does not mark the endpoint externally exposed.
The standalone `backfill-parent-uris` command remains a generic CLI host with
**no HTTP listener or scheduler**. Invalid Jetstream credentials still exit
with code 2 before starting the monitor listener.

`MonitorSupervisor` owns the replay task as a hosted service and supplies a
`live`-tagged check. Monitor `/alive` requires both HTTP responsiveness and an
active supervisor lifetime; `/health` additionally requires MySQL readiness.
Before startup or after supervisor termination, its check is unhealthy.
Schema initialization completes before the monitor listener starts,
so connection refusal during initialization is expected: configure an
appropriate container startup grace period. Graceful host shutdown cancels
and awaits replay, the actor updater and their heartbeats; unexpected
supervisor termination is logged and exits with failure.

These checks deliberately do **not** judge event throughput, checkpoint age,
or heartbeat freshness. Quiet live streams, archive quota waits, normal
network retries, and manual repair cooldowns do not themselves make the
supervisor unhealthy or trigger restart storms. A MySQL outage fails readiness
but not process liveness while the supervisor is retrying. A responsive HTTP
listener and independently refreshing heartbeat cannot prove that replay is
making progress: a stalled-but-running worker may remain live. No watchdog,
automatic stall exit, or restart policy is implemented.

For a future Docker image, configure explicit ports, for example
`ASPNETCORE_URLS=http://0.0.0.0:8080` for the API and
`ASPNETCORE_URLS=http://0.0.0.0:8081` for the monitor. Example Dockerfile probes:

```dockerfile
# API image
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 \
  CMD curl --fail --silent --show-error http://127.0.0.1:8080/alive || exit 1

# Monitor image (use this instead in that image)
HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --retries=3 \
  CMD curl --fail --silent --show-error http://127.0.0.1:8081/alive || exit 1
```

These examples require `curl` and a shell **already present in the image**;
slim/chiseled .NET images may provide neither. Install an appropriate probe
tool in your future Dockerfile or use your orchestrator's native HTTP probe.
Use `/health` instead for dependency readiness (for example Kubernetes
readiness), while `/alive` is suitable for liveness. Adjust the startup grace
period for database migration time. Docker marking a container **unhealthy**
does not automatically restart it; restart-on-exit policies and orchestrator
liveness/restart decisions are separate deployment configuration.

The reply summary counts rows in `Hits` (one per matching post, not distinct
authors), with no date filter. Right Jerry means the immediate `ParentAuthorDid`
equals `did:plc:vc7f4oafdgxsihk4cry2xpze`; every other immediate parent DID counts
as wrong Jerry, regardless of display name or handle. Total equals right plus
wrong. An empty database returns three zeros. One aggregate SQL statement keeps
the counts internally consistent while replay writes continue. Counts reflect
data recorded so far, not a claim that historical replay is complete.
The right-aligned Refreshing button at the top of the footer re-fetches the homepage's API
statistics and re-renders its tables and charts without a full page reload.
Statistics also refresh automatically every 150 seconds (2.5 minutes) while
the page is visible. Manual and automatic refreshes share the same cooldown:
either resets the automatic timer and disables the button with a countdown.
Hidden pages pause automatic requests and refresh once when visible again if
overdue. This is a page-local UI cooldown, not a server-side rate limit.
The frontend also fetches uncached counts on page load or browser reload; database/API errors
are shown as errors, never as zero counts.

Below the total summary and before the charts, the top-five posts table ranks
Jerry's **parent posts**, not the replies themselves. It counts deduplicated,
recorded matching replies across all time, excluding wrong-Jerry replies and
unresolved/null parent URIs. Grouping uses both the parent URI hash and full URI
so hash collisions cannot merge different posts. An empty database returns an
empty array and an explicit empty state; unavailable parent URIs are never invented.
The website fetches text in one browser-side batch (up to five URIs) from public
Bluesky `app.bsky.feed.getPosts`, validating post identity and author. Links use
Jerry's stable DID and the parent post's record key. Text is escaped plain text
with line breaks preserved. Deleted or omitted posts show “Post unavailable”;
valid empty text shows “Post has no text”. Request or validation failures show an
explicit error and retry button, not a successful empty result. Rankings and
recorded counts remain visible even when public post text cannot be loaded.
Reloading fetches a fresh ranking and text; canceled/unmounted requests cannot
replace the current list. The .NET API does not fetch public post text.

The top-ten table ranks authors by their all-time number of matching replies
whose immediate parent is the right Jerry. It counts posts, not distinct parent
posts, and excludes replies to anyone else. Counts are descending, with DID
ascending as a deterministic tie-breaker; at most ten authors are returned.
Handles come from `Actor` at query time, so renames do not split an author's
counts. Authors without a known handle still appear with their DID. Profile
links use DIDs so they remain stable across handle changes. With no matching
replies the endpoint returns an empty array and the UI displays an empty state.

The monthly bar chart counts matching replies to the right Jerry by the post's
UTC `CreatedAt`, not ingestion time. It includes the current UTC calendar month
through the present instant plus the previous five months, filling missing months
with zeros and excluding future-dated posts.
Bars share a zero baseline and display exact counts; page load and browser reload fetch
the latest data. As with other statistics, incomplete archive replay can produce
incomplete historical counts.

Click the six-month chart (or focus it and press Enter/Space) to open the all-time
monthly chart above the homepage. It counts only replies to the correct Jerry,
includes zero-count months, and excludes future posts. Full history loads on
demand through a server-side Next.js proxy; API addresses stay server-only.
The modal supports Close, Escape, backdrop dismissal, loading/error/retry states,
and horizontal scrolling for long histories.

Click the top-ten table (or focus its popup button and press Enter/Space) to open
the full ranked list of users and their all-time matching reply counts to the
correct Jerry. Profile links still navigate to Bluesky. The list loads on demand
through a server-side proxy, scrolls within the popup, and supports the same
close, loading, error, and retry behavior as the all-time chart.

Hover over a profile link in either user list to preview the user's avatar,
display name, bio, and follower/following/post counts. Profiles are fetched
directly by the browser from Bluesky's public `app.bsky.actor.getProfile` API
only when a card opens. Successful responses are cached by DID in page memory
for 15 minutes, shared between both lists, with concurrent requests coalesced
and at most 250 cached profiles. Reloading the page clears the cache. Failed
requests show an error with retry and are not cached.
HTTP and HTTPS URLs in profile text are clickable and open in a new tab.
Handle mentions such as `@bsky.app` are linked to DID-based Bluesky profiles only
after the browser confirms they exist through the public `resolveHandle` API.
Resolution results are shared and cached in page memory for 15 minutes (up to
250 entries); unknown accounts stay plain text, and transient lookup failures
are logged and not cached. Email addresses are not treated as mentions.

The footer shows when statistics last changed through a new hit insertion, not
the post's creation date or the replay checkpoint time. Duplicate deliveries,
failed transactions, and actor handle updates do not advance this timestamp.
Existing hits cannot be backdated accurately; the timestamp remains unknown
until a new hit is inserted after this feature is deployed.
The browser formats the date using its preferred language and local time zone
(including locale-default hour-cycle preferences). Before hydration or without
JavaScript, a UTC timestamp is displayed instead.

## Packages and testing

The **CI Build** GitHub Actions workflow runs on pushes to `main` and
on pull requests targeting `main`. Separate Ubuntu jobs build .NET 10 and run all
Microsoft.Testing.Platform tests (including isolated Docker/MySQL and Next.js
integration), and install, lint, type-check, test, and production-build the
frontend with Node.js 26. The monitor is excluded from integration startup, so
CI needs no archive API key and does not contact the metered archive.
TRX/diagnostic artifacts and frontend JUnit results are retained for 14 days,
including failed runs. After the entire CI run completes, the **Test Results**
workflow downloads all test-result artifacts and invokes
`EnricoMi/publish-unit-test-result-action` exactly once over the combined TRX
and JUnit reports, publishing a check, job summary, failure annotations, and
a PR comment. This also aggregates future matrix jobs; each matrix leg must
upload a uniquely named artifact matching `*-test-results*`.

Build jobs retain read-only permissions. Only the reporting job has permission
to write checks and PR comments; it never checks out or executes PR code.
The original CI event is preserved so reporting also works for Dependabot and
fork PRs. Reports are published for successful and failed runs, not canceled
runs; reporting fails when no test results are available rather than producing
a passing result. The original CI checks remain the required merge gates.
Both workflows pin action versions to immutable commits. The reporting workflow
must be merged into the default branch before its `workflow_run` trigger is active.

The **GitHub Actions security scan** workflow runs zizmor on pushes to `main`
and pull requests targeting `main`. It scans repository workflows and local
actions and uploads SARIF findings to GitHub's Security tab. In this mode,
findings do not fail the scan job; use code-scanning merge protection to gate
findings. The action is SHA-pinned and the scanner version is fixed for
reproducible scans.

The **CodeQL** workflow analyzes C# and JavaScript/TypeScript on pushes to `main`,
pull requests targeting `main`, and weekly. Its independent language jobs
upload results to code scanning. C# analysis uses an explicit .NET 10 Release
build; JavaScript/TypeScript analysis requires no build. These scans use the
public repository's free code-scanning support; changing visibility to private
may require a Code Security entitlement. Neither workflow changes merge
protection rules automatically.

The **Dependency Review** workflow reviews dependency changes in PRs targeting
`main`, using SHA-pinned `actions/dependency-review-action`. Its license allowlist
in `.github/dependency-review-config.yml` reflects SPDX identifiers in the
existing dependency graph, including LGPL (sharp/libvips), MPL, and JSON.
This is an admission policy, not a legal compatibility assessment.
The nonstandard `LicenseRef-scancode-sonar-sal-1.0` license is handled by an
exception for `SonarAnalyzer.CSharp` 10.35.0.4138, not by globally allowing unknown
licenses. The same version-specific treatment applies to
`Microsoft.Testing.Extensions.CodeCoverage` 18.11.0's Microsoft .NET Library
license. Review and update these exceptions deliberately when those packages
change. License exceptions do not exempt packages from vulnerability checks.
Undetected licenses are reported as warnings according to the action's policy.
Vulnerability checking retains the action's default low-severity/runtime-scope
threshold, and the workflow does not change required merge checks.

NuGet Central Package Management is enabled in `Directory.Packages.props`.
All explicit package versions belong there; project `PackageReference` items
have no versions. The AppHost uses `Microsoft.NET.Sdk` with explicit Aspire
hosting packages and registers .NET resources by project path. The MSTest SDK
version is managed under `msbuild-sdks` in `global.json`. C# is pinned to version
13.

`nuget.config` restores all packages, including `idunno.AtProto`,
`idunno.Bluesky`, and the transitive `idunno.AtProto.Types` package, from
nuget.org. The monitor's pinned versions are in
`Directory.Packages.props`; `idunno.AtProto.Jetstream` is a namespace in the
`idunno.AtProto` package, not a separate package.

`.github/dependabot.yml` checks NuGet dependencies at the solution root, npm
dependencies in `JerryChart.Web`, and GitHub Actions daily, with a seven-day
cooldown for version updates. Regular update PRs are enabled, not just security
updates. NuGet updates use nuget.org without a custom prerelease registry.
Groups retain the upstream test/JWT and CodeQL patterns and add
Aspire, MSTest/Testing.Platform, idunno, OpenTelemetry, Next.js, React, and
Tailwind groups. Dependencies outside those patterns remain eligible for
individual updates. Both frontend and lint-package lockfiles are monitored;
ESLint and TypeScript major updates are held for coordinated tooling migrations.

`global.json` selects the .NET 10 **Microsoft.Testing.Platform** `dotnet test`
runner, and `JerryChart.Tests` uses `MSTest.Sdk` with its native MTP runner.
There is no VSTest or `Microsoft.NET.Test.Sdk` configuration.

```powershell
dotnet test --solution JerryChart.slnx --report-trx
```

Integration tests require Docker and Node.js. They start the Aspire application
with an ephemeral MySQL container (no development data volume), omit the live
monitor to avoid contacting the metered archive, and verify MySQL hit
deduplication, author indexes, checkpoint restoration, exclusive cursor ownership,
schema cleanup, statistics API contracts, and frontend report rendering.
Resources are disposed at test completion. To run only the unit tests without Docker:

```powershell
dotnet test --solution JerryChart.slnx --filter "TestCategory!=Integration"
```

The full frontend integration test runs `npm ci`; stop any frontend dev server
using this worktree before running it. The monitor-only integration test
`MonitorStateAndHitsSurviveRestart` does not install or run the frontend and
requires only Docker.

Frontend checks:

```powershell
Set-Location JerryChart.Web
npm ci
node --test tests\top-reply-posts.test.cjs
npm run lint
npm run typecheck
npm run build
```

With dependencies already installed and a dev server active, skip `npm ci` and
the production build. The isolated Node/TypeScript tests exercise ranking and
public post validation, rendering, loading/error/retry states, and cancellation
without installing packages or contacting Bluesky.

To run Next.js independently, set `API_BASE_URL` to the running API's HTTP
endpoint before `npm run dev`. Keep this server-only variable unprefixed by
`NEXT_PUBLIC_`.

The frontend uses React/React DOM 19.3, TypeScript 7, ESLint 9 with the
Next.js 16.3.8 flat configuration. Node 26 is required
and its type definitions match the runtime. `npm run typecheck` generates
Next.js route types before invoking TypeScript, so it works on a clean checkout.
Next.js builds use the TypeScript CLI; Node tests use esbuild to transpile
the real source modules because TypeScript 7 no longer exposes the old
JavaScript compiler API. Generated shadcn/ui components remain in the source
tree; package upgrades do not regenerate them.
The unused shadcn CLI is not installed: its transitive `deepmerge` dependency
has no patched release for
[GHSA-gcqx-w48m-w2h4](https://github.com/advisories/GHSA-gcqx-w48m-w2h4).
Maintain generated components directly rather than downloading the vulnerable
CLI through `npx shadcn@latest`. Reintroduce the CLI only when a supported
dependency chain resolves the advisory.
ESLint remains on 9.x because the Next.js React/import/accessibility plugins
do not yet support ESLint 10. The private `tooling/lint` npm package supplies
TypeScript 6 to `eslint-config-next` and its lint dependencies, which still require the
JavaScript compiler API. The application and Next.js build use TypeScript 7.
The frontend's postinstall installs the locked lint dependencies separately,
avoiding incompatible compiler peers in the application dependency tree.

**Accepted developer-tool advisory:** Next.js lint tooling
depends transitively on `braces` through glob-processing packages.
[GHSA-vfj7-8cjw-p6xm](https://github.com/advisories/GHSA-vfj7-8cjw-p6xm)
reports stack-exhaustion denial of service from deeply nested patterns, with no
patched `braces` release currently available. These dependencies are development
tools, not application runtime dependencies. Keep tool inputs trusted and review
the advisory when updating packages; the accepted risk is not an audit-clean
result. Do not use `npm audit fix --force` to silently downgrade this toolchain.
