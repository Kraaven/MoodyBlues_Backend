# MoodyBlues Backend

The server side of MoodyBlues, an ASP.NET Core (.NET 11) app backed by Postgres. It:

- receives recordings from Unity games: the handshake, the scene check, scene uploads, and the
  binary event stream (`/stream`, a WebSocket);
- stores each recording as an append-only raw log and compiles it into a replay file in the
  background;
- keeps every uploaded version of every scene, so old recordings keep replaying against the
  scene they were recorded in;
- serves the dashboard API (cookie-authenticated) used by `MoodyBlues_FrontEnd`.

The wire protocol is specified in `MoodyBlues_Unity/Spec.md`. If this README and the code disagree,
the code is right.

## Requirements

- [.NET 11 SDK](https://dotnet.microsoft.com/download), for `dotnet build` and `dotnet test`
- Docker with Docker Compose, for running the deployed stack

## Build and test

```bash
dotnet build
dotnet test
```

## Running the server (Docker, Linux)

`docker-compose.yml` defines the stack (Postgres and the backend), built from the `Dockerfile`.
`deploy.sh` stands it up on a Linux box and manages it afterwards.

```bash
curl -O https://raw.githubusercontent.com/Kraaven/MoodyBlues_Backend/main/deploy.sh
chmod +x deploy.sh
./deploy.sh              # clones the repo if needed, builds, and starts everything
```

```
./deploy.sh start     # (default) build if needed and start
./deploy.sh stop      # stop; data is kept
./deploy.sh restart   # stop, then start
./deploy.sh reset     # stop, git pull, rebuild, start: the update command; keeps all data
./deploy.sh logs      # follow both containers' logs
./deploy.sh status    # container status
./deploy.sh backup    # age-encrypted dump of the database + scene/session files into ./backups/ (see "Backup and restore")
./deploy.sh restore <archive>   # restore such an archive into this stack, replacing its data (asks for confirmation)
./deploy.sh wipe      # DELETES ALL DATA and starts an empty stack (asks for confirmation)
```

All state lives in Docker named volumes (`moodyblues-db-data`, `moodyblues-scenes`,
`moodyblues-sessions`), so `stop`, `restart` and `reset` never lose data. Database migrations run
automatically at startup. Volumes do not survive the disk they are on; see "Backup and restore".

**`wipe`** prints what it will delete (the database, every stored scene file, every session and
replay file), then asks you to type `wipe`; any other answer aborts with nothing deleted.
`./deploy.sh wipe --yes` skips the question, for scripts. It then runs `docker compose down -v`
(removing the three volumes above) and `docker compose up -d --build`, and the backend creates
the empty schema at startup. Run `backup` first if there is anything to keep.

Create a `.env` file next to `docker-compose.yml`:

```
MOODYBLUES_DB_PASSWORD=<random password>
MOODYBLUES_PUBLIC_HOST=your-domain.example.com
MOODYBLUES_JWT_SECRET=<long random secret, e.g. `openssl rand -base64 48`>
MOODYBLUES_KEY_ENCRYPTION_SECRET=<a different long random secret, e.g. `openssl rand -base64 48`>
MOODYBLUES_TRUSTED_PROXIES=<the reverse proxy's container name, e.g. npm-proxy-1>
MOODYBLUES_TRUST_CLOUDFLARE=true                  # only behind Cloudflare, with the origin restricted to its IP ranges
MOODYBLUES_CORS_ORIGIN=https://your-dashboard.example.com
MOODYBLUES_ADMIN_EMAIL=Support.Moody.Blues@gmail.com   # the one admin account (this is the default); sign-in codes are emailed here
MOODYBLUES_ADMIN_PASSWORD=<strong, unique password>    # required while the admin account does not exist yet; NOT the SMTP/Gmail app password
MOODYBLUES_SMTP_HOST=smtp.example.com             # required over https; see "Email" for the other SMTP variables
# Optional: Lax when the dashboard and API are on the same site, e.g. moodyblues.example.com + moodyblues-api.example.com
# (default: None over https; see "Dashboard sign-in")
# MOODYBLUES_COOKIE_SAMESITE=Lax
```

`docker-compose.yml` refuses to start without `MOODYBLUES_DB_PASSWORD`, `MOODYBLUES_PUBLIC_HOST`, `MOODYBLUES_JWT_SECRET`,
`MOODYBLUES_KEY_ENCRYPTION_SECRET`, `MOODYBLUES_CORS_ORIGIN`, `MOODYBLUES_TRUSTED_PROXIES` and `MOODYBLUES_SMTP_HOST`. The
admin variables are optional for the server but needed for the admin dashboard (see "Admin and limits"). There are no
quota variables: limits live in the database. For local dashboard development, add `http://localhost:5173` to
`MOODYBLUES_CORS_ORIGIN` on a development machine only, never in production.

`MOODYBLUES_CORS_ORIGIN` must list exact origins (scheme, host and port, no path). `*` is refused
at startup, because the dashboard sends cookies. A `MOODYBLUES_JWT_SECRET` shorter than 32 bytes
is refused too, and so is a `MOODYBLUES_KEY_ENCRYPTION_SECRET` shorter than 32 bytes.

Postgres sets its password only when its volume is first created. If you change
`MOODYBLUES_DB_PASSWORD` later, the backend can no longer log in. Either change the password
inside Postgres too, or start over with `./deploy.sh wipe`, which **deletes all data**.

The Dockerfile's Node.js / `ktx` / script-dependencies layer takes several minutes on a cold build.
Docker caches it, so later builds are fast unless that block changes.

### Container security

- The server runs as the non-root `app` user from the .NET base image.
- The image creates `/app/data` owned by `app`, so fresh volumes are writable as they are. The
  entrypoint (`docker-entrypoint.sh`) runs the server directly, and if the container is started
  as root it drops to `app` first.
- `docker-compose.yml` limits the backend's memory, CPUs and process count. Override them with
  `MOODYBLUES_MEMORY_LIMIT` (default `4g`) and `MOODYBLUES_CPU_LIMIT` (default `2`) in `.env`.
- Docker's container logs rotate at 20 MB × 5 files per container.
- No ports are published. Postgres is reachable only on the compose network, and the backend
  only through the reverse proxy (below).

### HTTPS / TLS

Unity Player builds refuse plain HTTP and WS, so production needs TLS. The backend doesn't
terminate TLS itself. It joins an external Docker network named `proxy` as
`moodyblues-backend`, and an existing reverse proxy (Nginx Proxy Manager on our server) serves it.

1. `docker network create proxy`, if that network doesn't exist yet.
2. Start the stack so the backend joins the network.
3. In Nginx Proxy Manager, **Add Proxy Host**:
   - Domain: `MOODYBLUES_PUBLIC_HOST`
   - Scheme `http`, forward host `moodyblues-backend`, port `8765`
   - **Websockets Support: on** (`/stream` is a WebSocket)
   - SSL: a Let's Encrypt certificate, with **Force SSL** on
4. Point DNS at the server. Proxying through Cloudflare is fine.

`docker-compose.yml` sets `MOODYBLUES_PUBLIC_SCHEME=https` and `MOODYBLUES_PUBLIC_PORT=443`, so
the handshake hands clients `wss://` and `https://` URLs. The connection string pasted into Unity
(see "Who can send data") then has the form `https://mbr_...@your-domain.example.com` (record key) or `https://mbu_...@your-domain.example.com` (upload key).

**Cloudflare and idle connections.** Cloudflare resets a WebSocket whose server side stays
silent for about a minute, even while the game is streaming to it. The server therefore sends a
one-byte `KeepAlive` message down every `/stream` connection every 10 seconds
(`MOODYBLUES_STREAM_HEARTBEAT_SECONDS`). The game ignores it.

**Rate limiting and client IPs.** With `MOODYBLUES_TRUST_FORWARDED_HEADERS=true` (set in compose),
rate limits key on the forwarded client address (`X-Forwarded-For`). Only the proxies listed in
`MOODYBLUES_TRUSTED_PROXIES` are believed (comma-separated container names or hostnames, IP
addresses or CIDR ranges); hostnames are resolved once at startup and the addresses are logged.
The server refuses to start with forwarded headers on and no trusted proxy listed, because
otherwise any container on the shared Docker `proxy` network could spoof its address. Restart the
backend if the proxy container gets a new address. Behind Cloudflare that address is a shared edge
address, so set `MOODYBLUES_TRUST_CLOUDFLARE=true` as well, and the limits key on the
`CF-Connecting-IP` header instead. **With that on, the origin must accept traffic from Cloudflare's
IP ranges only** (firewall or proxy allow-list): the header is chosen by whoever sends the request,
so a client that can reach the origin directly could otherwise pick its own rate-limit bucket.
Without the setting the header is ignored. **In production behind Cloudflare,
`MOODYBLUES_TRUST_CLOUDFLARE` must be `true`**: otherwise every visitor shares the Cloudflare edge
address and so one rate-limit and login-throttle bucket.

### Running locally without Docker

Start a Postgres with a `moodyblues` role and database (`docker compose up -d db` does that on a development machine, but the compose file publishes no port, so use your own
Postgres or add a port mapping locally), then:

```bash
dotnet run --project src/MoodyBlues.Backend
```

It listens on `http://localhost:8765`. The Unity Editor allows plain HTTP, so a connection string
with `http://` can point at it directly.

### Configuration

Everything is optional except where a deployment needs it (see `.env` above). `docker-compose.yml` passes through only the
variables it lists (`MOODYBLUES_MEMORY_LIMIT` and `MOODYBLUES_CPU_LIMIT` are read by compose itself); to set one it does not
list, add it to the `environment:` block.

| Variable | Default | Meaning |
|---|---|---|
| `MOODYBLUES_HOST` | `localhost` | Bind address (`0.0.0.0` in Docker) |
| `MOODYBLUES_PORT` | `8765` | Listen port, for HTTP and the WebSocket |
| `MOODYBLUES_PUBLIC_HOST` | `MOODYBLUES_HOST` | Host handed to clients in `webSocketUrl` and `sceneUploadUrl`, and in the connection strings |
| `MOODYBLUES_PUBLIC_SCHEME` | `http` | `https` behind a TLS proxy, which makes the URLs `wss://` and `https://` |
| `MOODYBLUES_PUBLIC_PORT` | `MOODYBLUES_PORT` | Port handed to clients; left out of URLs when it is the scheme's default |
| `MOODYBLUES_DB_CONNECTION` | local `moodyblues` database | Postgres connection string |
| `MOODYBLUES_SCENES_DIR` | `data/scenes` | Scene files |
| `MOODYBLUES_SESSIONS_DIR` | `data/sessions` | Session raw logs and replay files |
| `MOODYBLUES_JWT_SECRET` | insecure dev value | Signs dashboard access tokens. **Set it in production** (32+ bytes): the server refuses to start with the default when `MOODYBLUES_PUBLIC_SCHEME=https`, warns about it over plain http, and refuses a shorter one |
| `MOODYBLUES_KEY_ENCRYPTION_SECRET` | insecure dev value | Derives the key that encrypts stored project keys; a secret of its own, so the JWT secret can change without losing them. Required in production, validated like the JWT secret (32+ bytes; the compose file refuses to start without it). Changing it leaves keys working but unreadable in the dashboard until rotated |
| `MOODYBLUES_TRUSTED_PROXIES` | none | Reverse proxies whose `X-Forwarded-*` headers are believed: comma-separated hostnames (resolved at startup), IPs or CIDR ranges, e.g. the proxy container name `npm-proxy-1`. Required when `MOODYBLUES_TRUST_FORWARDED_HEADERS` is on: the server refuses to start without it |
| `MOODYBLUES_CORS_ORIGIN` | `http://localhost:5173` | Comma-separated exact dashboard origins; `*` is refused |
| `MOODYBLUES_ACCESS_TOKEN_MINUTES` | `15` | Lifetime of the `mb_access` cookie |
| `MOODYBLUES_REFRESH_TOKEN_DAYS` | `14` | Lifetime of the `mb_refresh` cookie; each refresh issues a new one |
| `MOODYBLUES_COOKIE_SAMESITE` | `None` over https, `Lax` over http | SameSite of both cookies: `None`, `Lax` or `Strict`. `None` on plain http falls back to `Lax` (browsers reject it) |
| `MOODYBLUES_SMTP_HOST` | unset | SMTP server for verification and reset emails. **Required when `MOODYBLUES_PUBLIC_SCHEME=https`** (the server refuses to start without it). Unset over plain http: the emails (with their codes) are written to the server log instead |
| `MOODYBLUES_SMTP_PORT` | `587` | SMTP port |
| `MOODYBLUES_SMTP_USER`, `MOODYBLUES_SMTP_PASSWORD` | unset | SMTP credentials (no login when the user is unset) |
| `MOODYBLUES_SMTP_FROM` | `MoodyBlues <no-reply@PUBLIC_HOST>` | From header, for example `MoodyBlues <no-reply@example.com>` |
| `MOODYBLUES_SMTP_SECURITY` | `starttls` | `starttls`, `ssl` (implicit TLS, usually port 465) or `none` |
| `MOODYBLUES_TRUST_FORWARDED_HEADERS` | off | Trust `X-Forwarded-For` and `X-Forwarded-Proto` (proxy deployments only) |
| `MOODYBLUES_TRUST_CLOUDFLARE` | off | Use `CF-Connecting-IP` as the client address for rate limits and the login throttle. **Must be `true` in production behind Cloudflare** (otherwise all visitors share one bucket), and only with the origin restricted to Cloudflare's IP ranges (see "Rate limiting and client IPs") |
| `MOODYBLUES_STREAM_INACTIVITY_TIMEOUT_SECONDS` | `30` | Close a `/stream` connection that delivers no valid message for this long |
| `MOODYBLUES_STREAM_HEARTBEAT_SECONDS` | `10` | Interval of the server's KeepAlive on `/stream` |
| `MOODYBLUES_RECONNECT_GRACE_SECONDS` | `60` | How long a dropped recording waits for its game to reconnect before it is compiled |
| `MOODYBLUES_COMPILE_TIMEOUT_MINUTES` | `10` | One compile is stopped (and the session marked Failed) after this long |
| `MOODYBLUES_OPTIMIZER_SCRIPT` | `/opt/optimize-scene/optimize-scene.mjs` | Scene optimizer script (run with `node`; `tools/optimize-scene` in the repo) |
| `MOODYBLUES_OPTIMIZER_MEMORY_MB` | `2048` | Heap limit for the optimizer (Node) process |
| `MOODYBLUES_ADMIN_EMAIL`, `MOODYBLUES_ADMIN_PASSWORD` | `Support.Moody.Blues@gmail.com` (docker-compose), unset | The admin account; see "Admin and limits" |
| `MOODYBLUES_BACKUP_STATUS_FILE` | unset | File `deploy.sh backup` writes its finish time into (one ISO-8601 UTC timestamp). Read by `/health`, the admin overview and the stale-backup alert; docker-compose sets it to `/app/backup-status/last-backup`, a read-only mount of `backups/status/`. Unset: backups are not monitored |

Read by `deploy.sh` (from the environment or `backup.env` next to it, git-ignored), not by the server:
`MOODYBLUES_BACKUP_AGE_RECIPIENT` (age public key, required), `MOODYBLUES_BACKUP_REMOTE` (optional rclone destination),
`MOODYBLUES_BACKUP_AGE_IDENTITY` (private key file, restore only).

**Admin and limits.** Limits are not environment variables: they are settings in the database, edited in the admin
dashboard (`/api/admin/settings`, per-account overrides under `/api/admin/users/{id}/limits`; 0 means unlimited).
Defaults: storage 5 GB per account (all projects together), 10 projects, 20 recordings in progress, 2,000 sessions and
5 GB recorded per rolling 24 h, sessions of 6 h / 512 MB, scene uploads of 512 MB, 200 versions per scene, 2 GB free-disk
reserve; registration is **closed** until an admin opens it (`POST /auth/register` and `/auth/register/verify` answer 403; admins can always invite an address). Storage-type limits answer 507, rate-type
limits 429. The admin is defined by two variables:

| Variable | Default | Meaning |
|---|---|---|
| `MOODYBLUES_ADMIN_EMAIL` | `Support.Moody.Blues@gmail.com` (docker-compose; unset elsewhere) | The one admin account (compared case-insensitively). At every start it is made an admin (created first if missing) and every other account becomes a plain user. Unset: no admin, with a warning. Every admin sign-in needs a code emailed to this address after the password |
| `MOODYBLUES_ADMIN_PASSWORD` | unset | Initial password of the admin account, 8-1024 characters. Must be set in the server `.env` (a strong, unique password, not the SMTP/Gmail app password) while the account does not exist yet (the server refuses to start without it); sign-in codes are emailed to the admin email; afterwards the password is changed through "Forgot password" |

Admin sign-in: `POST /auth/login` with the admin's password answers 202 `{otpRequired, email, resendAfterSeconds}`
(no cookies) and emails an 8-digit code; `POST /auth/login/verify {email, password, code}` finishes it. The admin API
(`/api/admin/...`: `overview`, `users`, `users/{id}`, `users/{id}/limits`, `users/{id}/suspend`, `users/{id}/unsuspend`,
`users/{id}/delete`, `settings`, `jobs`, `audit`; the full list is under "Admin API") answers 403 to everyone else, re-checks the role in the database on
every request, and writes every change to the audit log; deleting an account and changing settings need the admin's password in the body.

`/handshake` is also limited per client IP **and key** (30 per minute), on top of the per-IP limit
all ingest routes share.

---

## Production deploy checklist

In this order (the migrations were squashed into one `Initial`, so an existing database cannot be upgraded and is reset):

1. **Take a backup:** `./deploy.sh backup` (needs `MOODYBLUES_BACKUP_AGE_RECIPIENT`; keep the archive and `.env` off the server too).
2. **Update `.env`:** add `MOODYBLUES_KEY_ENCRYPTION_SECRET`, `MOODYBLUES_TRUSTED_PROXIES`, `MOODYBLUES_ADMIN_EMAIL`,
   `MOODYBLUES_ADMIN_PASSWORD` and `MOODYBLUES_TRUST_CLOUDFLARE=true` (behind Cloudflare), and check `MOODYBLUES_SMTP_*`.
   Remove the old quota variables (`MOODYBLUES_MAX_*` and similar): they are ignored now, limits are edited in the admin dashboard.
3. **Pull the new code:** `git pull --ff-only` in the checkout (`wipe` builds what is checked out; it does not pull).
4. **Reset the database and deploy:** `./deploy.sh wipe` deletes the database, scenes and sessions (type `wipe` to confirm), then rebuilds
   and starts the stack; the backend creates the schema from `Initial` and the admin account at startup.
5. **Check `/health`:** `curl https://<MOODYBLUES_PUBLIC_HOST>/health` should answer `{"status":"ok",...}`. `degraded` until the first
   backup after the reset is normal.
6. **Sign in as the admin:** use `MOODYBLUES_ADMIN_EMAIL` and the password; the 8-digit code arrives by email. Then open registration or
   invite people, and review the default limits.

Optional server-side hardening; each step changes the server and **needs the owner's explicit approval** before anyone does it:

- **S1:** restrict ports 80/443 on this host to Cloudflare's IP ranges (required for `MOODYBLUES_TRUST_CLOUDFLARE=true` to be safe).
- **S2:** set the reverse proxy's real-IP header to `CF-Connecting-IP`.
- **S4:** remove `http://localhost:5173` from the production `MOODYBLUES_CORS_ORIGIN`.

## How a recording flows

1. **Handshake.** The game calls `POST /handshake` with the project's record key, which creates a
   session in **Recording** and returns a WebSocket URL and a secret stream token.
2. **Scene check and upload.**
   - `POST /scenes/check` (upload key) says whether this scene version (its hash) is stored; the
     handshake reports it as `sceneMissing`.
   - If not, the Unity editor (at build time or from the MoodyBlues menu) or CI uploads it to
     `POST /scenes/{sceneId}` with the upload key. A game build only has the record key, so it
     cannot upload: if the version is missing, recording still works and the replay waits
     (**WaitingForScene**) until someone uploads it from the Editor.
   - Each new hash becomes a new numbered **version** of the scene.
3. **Streaming.** The game streams to `/stream`. Every valid message is appended to the session's
   raw log, tagged with its connection number. The game may reconnect; the new connection
   appends to the same log.
4. **End of recording.** The session is queued for compiling when either:
   - the game sends `EndSession` and closes, or
   - it has been gone for the reconnect grace period.
5. **Compile.** The compile worker builds the replay file from the raw log and that version's
   object registry. A session whose scene version hasn't been uploaded goes to
   **WaitingForScene**. It stays there with no time limit, and compiles as soon as that version
   is uploaded.

Session statuses: `Recording`, `Queued`, `Compiling`, `Ready`, `Failed`, `WaitingForScene`.

**Who can send data.** Every Unity-facing HTTP call carries one of the project's two keys in
`X-MoodyBlues-Ingest-Key`, and the key alone says which project the data is for. Everything is
keyed by the project's ID (a GUID): scenes, sessions, storage paths and dashboard routes.

| Key | Prefix | Lives in | Allows |
|---|---|---|---|
| **Record key** | `mbr_` | The Unity project settings asset; ships inside game builds and may be committed | `POST /handshake`, `GET /stream` (through its stream token), `GET /connection` |
| **Upload key** | `mbu_` | The developer's machine or CI (`UserSettings/`, or the `MOODYBLUES_UPLOAD_KEY` environment variable); never in a build | `POST /scenes/check`, `POST /scenes/{sceneId}`, `GET /connection` |

- The user copies a **connection string** per key from the project page, `https://mbr_<key>@<public
  host>` and `https://mbu_<key>@<public host>`, built from `MOODYBLUES_PUBLIC_SCHEME`,
  `MOODYBLUES_PUBLIC_HOST` and `MOODYBLUES_PUBLIC_PORT`. Unity splits it into the server address and
  the key, and sends the key only to that address.
- Each key is its prefix + 256 random bits. The database keeps its SHA-256 (unique index, used for
  the lookup), an AES-256-GCM encrypted copy so the dashboard can show the connection string at any
  time, the first characters (prefix) and the creation time. The encryption key is derived from
  `MOODYBLUES_KEY_ENCRYPTION_SECRET`; the associated data is the project ID and the key kind, so a ciphertext
  cannot be moved to another project or from one column to the other. Changing the secret leaves
  every key working, but the dashboard can no longer decrypt them: the connection strings come back
  null and the owner has to rotate.
- A valid key of the wrong kind gets **403** with a message naming the key the endpoint needs;
  an unknown or missing key gets **401**.
- `POST /api/projects/{id}/record-key` and `POST /api/projects/{id}/upload-key` replace one key
  each; the old one stops working at once. Both rotations are in the audit log, separately.
- No dashboard route accepts either key. **Treat the record key as extractable**: it is in every
  build. What it can do is bounded: start sessions and stream into them, within the account's limits
  (concurrent sessions, sessions and recorded bytes per day, project storage, the server's free
  disk). The owner can switch recording off for a project at any time
  (`PUT /api/projects/{id}/recording`), and rotating the record key shuts the leak. A leaked
  upload key is worse (it can add scenes), so it must stay out of builds and repositories.
- **Uploaded GLBs must be self-contained.** Every `buffers[].uri` and `images[].uri` in the GLB's
  JSON chunk must be a `data:` URI; anything else (a file path, `file://`, a URL) is a 400, because
  a loader that followed it would read that file from the server's disk. The upload endpoint checks
  the JSON chunk, the registry reader (SharpGLTF, from a stream) and the optimizer (it reads the
  bytes itself and uses `readBinary`, after the same check) each refuse external references too.
- **The optimizer is sandboxed.** Node runs with an empty environment (only `PATH`, a work-directory
  `HOME` and `TMPDIR`, and `NODE_OPTIONS`) and with `--permission`: it may read its own script and
  `node_modules`, the one input file and its private work directory, and write only to that work
  directory (removed afterwards). It may spawn the `ktx` tool and load native addons (sharp);
  network and worker threads are off.

## Unity-facing API

Errors common to all of these: **401** missing, wrong or rotated key (the body says which);
**403** a valid key of the wrong kind (the body names the key the endpoint needs).

### `GET /connection`

The editor's *Test Connection*. Accepts either key and returns
`{ "projectName": "...", "keyKind": "record" | "upload" }`, 401 otherwise. Read-only, rate-limited
like the other ingest routes.

### `POST /handshake` (record key)

```json
{ "sceneId": "...", "sceneHash": "<64 hex>", "sessionId": "<client GUID>" }
```

```json
{ "webSocketUrl": "wss://host/stream", "streamToken": "...", "sceneMissing": true }
```

`sceneMissing` means the server has no copy of this scene version. Recording works regardless; the
replay waits until the version is uploaded from the Editor (the record key cannot upload).

- **Recording paused for the project** (`PUT /api/projects/{id}/recording`): 403
  `Recording is paused for this project.` `/stream` refuses new connections of a paused project
  too, and pausing closes its live streams.
- **Account storage full, or the server low on disk** (the free-disk reserve setting): 507. A
  recording that fills either while streaming is closed within about ten seconds.
- **Too many recordings in progress, too many sessions started in the last 24 hours, or too many
  bytes recorded in the last 24 hours:** 429.
- **Retries:** a retried handshake with the same `sessionId` reuses the session and issues a new
  token; the old token stops working.

### `POST /scenes/check` (upload key)

```json
{ "sceneId": "...", "sceneHash": "<64 hex>" }
```

```json
{ "sceneUploadRequired": true, "sceneUploadUrl": "https://host/scenes/..." }
```

Same validation and rate limit as the handshake. It doesn't create a session.

### `POST /scenes/{sceneId}?sceneHash=...` (upload key)

- **Body:** the `.glb`, usually with `Content-Encoding: gzip`.
- **Versions are immutable.** Uploading a hash that is already stored returns 200 and changes
  nothing.
- **A new hash becomes the scene's current version,** and the previous ones are archived. Its
  waiting sessions are queued.
- **Storage:** each upload writes its own file under `{ScenesDir}/{projectId:N}/{sceneId}/{hash}/`
  (`N` is the GUID without dashes), so concurrent uploads of the same hash can't replace each
  other's file.
- **Errors:** 401/403 as above, 400 not a GLB, a GLB whose JSON chunk cannot be read, or a GLB with
  an external buffer/image URI (the file is deleted), 413 too large, 507 version limit, account
  storage (checked before and again after the bytes are written) or server disk space reached.

The upload is processed in the background (`Scenes/Processing/`):
1. The **object registry** (`registry.json`) is built from the GLB's `extras.objectId` nodes,
   with node-count, depth and cycle limits, because the GLB is untrusted input.
2. `tools/optimize-scene/optimize-scene.mjs` (Node, with `@gltf-transform/*` pinned in its
   `package.json`) produces a meshopt/KTX2 optimized GLB for the viewer: dedup, weld, prune of
   unused data, textures resized to at most 2048 px and encoded as KTX2 (ETC1S; UASTC for
   normal, occlusion and metallic-roughness maps; needs the `ktx` tool from KTX-Software), then
   meshopt compression. The node hierarchy, node transforms and every node's `extras` are left
   alone because replays address nodes individually: no instancing, flattening, joining,
   palette or simplification, empty leaf nodes are kept, and vertex positions are not
   quantized (that would rewrite node transforms). The result is stored once, brotli-compressed
   (`optimized.glb.br`; on a sample scene brotli was 14% smaller than gzip). If optimization fails, the original upload is served instead.

   The viewer's baked lighting survives it: the root `MOODYBLUES_scene` extension (never
   required) is round-tripped with every member, its lightmap textures are kept (they are
   references, so prune cannot drop them) and encoded as KTX2 UASTC in linear color with alpha
   (RGBM; never ETC1S or sRGB); `TEXCOORD_1` is kept on the meshes of nodes with
   `extras.lightmap` (other unused attributes are still removed); and UVs are quantized at
   16 bits. `npm test` in `tools/optimize-scene` runs the optimizer's tests (the KTX2 assertions
   are skipped when `ktx` is not installed).

### `GET /stream` (WebSocket)

- **Auth:** the handshake's stream token, in the `X-MoodyBlues-Stream-Token` header of the
  upgrade request. It is not accepted in the URL, so it stays out of proxy and access logs.
  Only its hash is stored. Reconnects of the same recording send the same token.
- **Messages:** binary only, each a run of whole events (protocol v4 only; see `Spec.md`). A
  message that doesn't decode is recorded as a data gap.
- **Refused connections:** any protocol version other than 4, or a connection that doesn't start
  with `BeginSession`, is refused.
- **Message size:** messages up to 160 KB are accepted; the client's largest setting is 128 KB.

## Dashboard API

Every `/api` route needs a signed-in user (below) and checks that the caller owns the
project. Another user's data returns 404, so its existence isn't revealed. Enums are sent as
names, for example `"Ready"`.

### Email

Verification emails need an SMTP server. Set `MOODYBLUES_SMTP_HOST` (and port, user, password, from, security: see the
configuration table). Without it the server writes each email, code included, to its log with a
startup warning, which is enough for development and a first deployment: read the code from
`docker compose logs backend`.

Gmail example (a Gmail account allows about 500 messages a day):

```
MOODYBLUES_SMTP_HOST=smtp.gmail.com
MOODYBLUES_SMTP_PORT=587
MOODYBLUES_SMTP_SECURITY=starttls
MOODYBLUES_SMTP_USER=you@gmail.com
MOODYBLUES_SMTP_PASSWORD=<a Google App Password>
MOODYBLUES_SMTP_FROM="MoodyBlues <you@gmail.com>"
```

The password must be a Google App Password (the account needs 2-Step Verification), not the
account password. Keep the From address the same as the Gmail address: Gmail rewrites a different one.

### Dashboard sign-in

Accounts are created and recovered with emailed codes and sign in with email and password; both end in
the same two cookies.

- **Cookies.** Sign-in and registration set two httpOnly cookies (Secure over https):
  - `mb_access`, path `/`: a JWT, 15 minutes by default;
  - `mb_refresh`, path `/auth`: an opaque token, 14 days by default, stored only as a hash.
  Script never sees either. A `Bearer` header is also accepted, for tools.
- **Refresh.** `POST /auth/refresh` exchanges `mb_refresh` for a new pair and revokes the old
  refresh token. Presenting a revoked one again (a stolen copy, say) revokes the whole chain and
  signs that browser out; a second tab refreshing within 30 s of the first is not treated as
  reuse.
- **CSRF.** Every `POST`, `PATCH`, `PUT` and `DELETE` under `/api` and `/auth` must carry the
  header `X-MoodyBlues-Client` (any value; the dashboard sends `dashboard`), or it gets 403. A
  cross-site form cannot add a header, and a cross-site script cannot send one without passing
  CORS.
- **SameSite and hosting.** If the dashboard and the API are on the same site (for example
  `app.example.com` and `api.example.com`), set `MOODYBLUES_COOKIE_SAMESITE=Lax`. If they are on
  different sites (for example `*.vercel.app` and your own domain), the cookies are third-party
  cookies and need `None` (the https default). Safari, and Firefox in strict mode, block
  third-party cookies, so there sign-in will not stick. Host the dashboard on a subdomain of the
  API's site to avoid that.
- **Email codes.** Registration and password reset use an 8-digit code, valid 10 minutes, usable
  once, dead after 5 wrong guesses, replaced (the older ones stop working) by a newer one, not
  re-sent within 60 s of the last, and at most 5 are issued per address and purpose in any rolling
  24 hours (beyond that nothing is sent; the client still gets the same 202). Each guess is counted
  by one atomic database update before it is evaluated, and consuming a code is atomic too, so
  parallel requests cannot guess more than 5 times or use a code twice. Only an HMAC of the code is
  stored, keyed from `MOODYBLUES_JWT_SECRET`. Registration stores no password: `POST /auth/register`
  takes only the email, and the password is sent with the code to `POST /auth/register/verify`, so
  nobody can choose the password of an address they do not control. Emails are queued and sent by a
  background service, so a slow or failing SMTP server never slows or fails a request.
- **Login throttle.** Failures are counted per (email, client IP): 10 within 15 minutes block that
  email from that address only, so someone guessing from elsewhere cannot lock the owner out, who
  signs in normally from their own address. A second limit of 50 failures per email within 15
  minutes, from any addresses, stops a distributed guesser. A blocked caller gets **429** ("Too many
  sign-in attempts. Try again in N minutes, or reset your password by email.", plus `Retry-After`),
  even with the right password, after paying for a full password check. Unknown emails are throttled
  the same way, so it reveals nothing. The state is in memory: a restart (or a second instance)
  forgets it, which at worst grants one more window of guesses. The per-IP rate limit on `/auth`
  applies as well, and the client address honours `MOODYBLUES_TRUST_CLOUDFLARE`.
- **Revocable access tokens.** Each account has a security stamp that every access token carries
  and every request checks (cached in memory, five minutes at most). A password reset rotates
  it, ending all access tokens issued before; a deleted account's tokens fail too.
- **Replay caching.** Replay downloads (owner and share routes) carry a strong `ETag` and stay
  `private, no-cache`, so a reopened replay revalidates and gets a bodyless 304 until the session is
  recompiled.
- **Passwords.** PBKDF2-SHA256 with 600,000 iterations.
- **No account probing.** A failed sign-in always says "Wrong email or password." and takes as
  long as a real check. Registering and asking for a password reset always answer 202 with the
  same body, whether or not the address has an account; the email (sent in the background, so
  timing does not differ either) is what tells the owner.
- **Headers.** Every API response carries `Content-Security-Policy: default-src 'none';
  frame-ancestors 'none'; base-uri 'none'`, `X-Content-Type-Options: nosniff`,
  `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer`, `Cross-Origin-Opener-Policy:
  same-origin`, and HSTS over https. The dashboard's own CSP is in its `vercel.json`.

| Route | Purpose |
|---|---|
| `POST /auth/register` | `{ email }`. 403 while registration is closed. Otherwise emails an 8-digit code; no account exists yet and no password is stored. Always 202 `{ email, resendAfterSeconds: 60 }` (400 only for an invalid email). An address that already has an account gets an "account exists" email instead of a code. Rate limited: 5 per 10 minutes per client |
| `POST /auth/register/verify` | `{ email, code, password, acceptTerms }` (`acceptTerms` must be true; 403 while registration is closed). Checks the password (8 to 1024 characters, else 400 with the length message, before the code is looked at, so a bad password does not burn a guess), then the code, then creates the account with that password and signs in: sets the cookies and returns `{ userId, email }`. 400 `That code is wrong or has expired. Request a new one.` otherwise |
| `POST /auth/invite/accept` | `{ email, code, password, acceptTerms }`: accepts an admin's invitation (72 h code), sets the password and signs in; works while registration is closed |
| `POST /auth/login` | `{ email, password }`: sign in; sets the cookies and returns `{ userId, email }` (the admin account instead gets 202 `{ otpRequired, email, resendAfterSeconds }` and no cookies). 401 for a wrong password, an unknown email, or an email with 10 failures in the last 15 minutes |
| `POST /auth/password/forgot` | `{ email }`. Emails a reset code if the account exists. Always 202 `{ email, resendAfterSeconds: 60 }`. Same rate limit as register |
| `POST /auth/password/reset` | `{ email, code, newPassword }`. Sets the password, signs every other browser out (all refresh tokens are revoked), signs this one in and returns `{ userId, email }`. 400 with the message above for a wrong code, or for a bad password length |
| `POST /auth/login/verify` | Admin only: `{ email, password, code }` with the 8-digit code emailed by `/auth/login`; signs in |
| `POST /auth/refresh` | New cookie pair from `mb_refresh`; 401 if it is missing, expired or revoked. Returns `{ userId, email }` |
| `POST /auth/logout` | Revokes the refresh token and clears both cookies (204) |
| `GET /auth/me` | The signed-in user: `{ userId, email }` |
| `GET /api/projects`, `POST /api/projects` | List / create projects. Creating one issues its record key and upload key. Both carry `id, name, createdAtUtc, sceneCount, recordKeyPrefix, recordKeyCreatedAtUtc, uploadKeyPrefix, uploadKeyCreatedAtUtc, recordingPaused`. Creating beyond the account's project limit is 409 with a message |
| `POST /api/projects/{projectId}/record-key`, `POST /api/projects/{projectId}/upload-key` | Replace that key: `{ connectionString, keyPrefix, keyCreatedAtUtc }`. The old key of that kind stops working. Audited separately (`project.recordKey.rotate`, `project.uploadKey.rotate`) |
| `PUT /api/projects/{projectId}/recording` | `{ "paused": bool }`: `{ recordingPaused }`. While paused, handshakes and new `/stream` connections are refused; pausing closes the project's live streams. Audited |
| `GET /api/projects/{projectId}` | A project and its scenes (each with its current version number), the key prefixes and creation times, `recordConnectionString` and `uploadConnectionString` for Unity (each null only when its stored key cannot be decrypted; rotate to get a new one), `recordingPaused`, `shareDefaults` (the share-settings template, an object or null) and `usage`: `{ storageUsedBytes, storageLimitBytes, recordingSessions, concurrentSessionsLimit, sessionsToday, sessionsPerDayLimit, recordedBytesToday, recordedBytesPerDayLimit }` (a limit of 0 means unlimited; "today" is the rolling last 24 hours) |
| `PUT /api/projects/{projectId}/share-defaults` | `{ "settings": object \| null }` sets (or clears) the project's template for share-viewer settings: `{ settings }`. New public links copy it; existing links are not changed. 400 unless the settings are a JSON object of at most 16 KB. Audited |
| `GET /api/projects/{projectId}/scenes/{sceneId}` | The scene: `projectId`, current version, archived versions (newest first, with session counts and sizes), and the number of sessions waiting for an un-uploaded version |
| `PATCH /api/projects/{projectId}/scenes/{sceneId}` | Rename (`{ "displayName": "..." }`; empty or null clears it, so the scene shows its `unityName` again) |
| `DELETE /api/projects/{projectId}/scenes/{sceneId}` | Delete the scene: closes its live recordings, then removes every version, session and file |
| `DELETE /api/projects/{projectId}/scenes/{sceneId}/versions/{n}` | Delete one archived version and its sessions (the current version can only go with the scene: 409) |
| `DELETE /api/projects/{projectId}/scenes/{sceneId}/archive` | Delete every archived version and their sessions |
| `GET /api/projects/{projectId}/scenes/{sceneId}/file?hash=` | A version's GLB (optimized if available); without `hash`, the current version. The stored compressed file (brotli for the optimized GLB, gzip for the original upload) is sent as it is (`Content-Encoding: br` or `gzip`, `Vary: Accept-Encoding`, no byte ranges) when the request accepts that encoding, and decoded on the fly otherwise. Every response carries `X-MoodyBlues-Decoded-Length` (the GLB size after decoding; CORS-exposed), since `Content-Length` is the stored size. The same goes for `GET /api/share/{token}/scene` |
| `GET /api/projects/{projectId}/scenes/{sceneId}/sessions` | Sessions, newest first. `?version=n` filters to one version (404 if it does not exist); `?awaitingScene=true` to sessions waiting for their scene |
| `GET /api/sessions/{sessionId}` | Session details: recording health counters and log counts, `isPublic`, `shareToken` and `shareSettings` (the link's viewer settings, an object or null) |
| `GET /api/sessions/{sessionId}/replay` | The compiled replay file, stored brotli-compressed: sent as is with `Content-Encoding: br` when the request accepts br, otherwise decompressed on the fly. `Vary: Accept-Encoding`; `X-MoodyBlues-Decoded-Length` carries the decoded size (CORS-exposed) |
| `PUT /api/sessions/{sessionId}/sharing` | `{ "isPublic": bool }` turns the public link on or off: `{ isPublic, shareToken }`. The token is created the first time it goes public and kept while private. A session that goes public with no `shareSettings` yet gets a copy of the project's `shareDefaults` (possibly none) |
| `PUT /api/sessions/{sessionId}/share-settings` | `{ "settings": object \| null }` sets (or clears) this link's viewer settings: `{ settings }`. Same validation as the project template (a JSON object, at most 16 KB, else 400). Audited |
| `POST /api/sessions/{sessionId}/sharing/reset` | Issue a new share token (the old link stops working): `{ isPublic, shareToken }` |
| `GET /api/share/{token}` | Anonymous (rate limited, 404 unless the session is public): `{ session, projectName, sceneName, sceneVersion, settings }`. `session` is the session detail without `projectId`, `isPublic`, `shareToken`, `shareSettings` and `compilerVersion`, and its `errorMessage` is always a fixed, user-facing sentence (the exception behind a failed compile is only in the server log); `sceneName` is the scene's display name, else its Unity name, else its id; `settings` is the link's settings, else the project's `shareDefaults`, else null |
| `GET /api/share/{token}/replay` | Anonymous: the session's replay file, served like the owner route above |
| `GET /api/share/{token}/scene` | Anonymous: the GLB of the version the session was recorded in |
| `GET /api/projects/{projectId}/onboarding` | Getting-started checklist: `clientConnected`, `connectionStringSet`, `firstSceneUploaded`, `firstSessionRecorded`, each with an `...AtUtc` time |
| `GET /api/projects/{projectId}/sessions` | Every non-failed session of the project, paged: query `sceneId, hash (one scene version), waiting (true = recorded in a version not uploaded yet; 400 with hash), from, to, minDurationSec, maxDurationSec, shared, hasIssues, tag, sort (created\|duration\|warnings\|errors\|label\|build), dir, page, pageSize (max 200)` -> `{ items, total, page, pageSize }` |
| `POST /api/projects/{projectId}/sessions/delete` | `{ sessionIds: [...] }` (max 200) bulk delete: `{ deleted, skipped: [{ id, reason }] }`; recording/compiling and foreign ids are skipped |
| `GET`/`PUT /api/projects/{projectId}/notifications` | `{ notifyOnReplay: "off" \| "failures" \| "all" }`: email the owner when replays finish (at most one email per project per 10 minutes) |
| `GET`/`POST /api/sessions/{sessionId}/notes`, `PUT`/`DELETE .../notes/{noteId}` | Owner notes on the timeline: `{ timeSec, text (1-2000) }`. `PUT .../sharing` also takes `includeNotes` and `allowEmbed` (kept when omitted); `GET /api/share/{token}` returns `allowEmbed` and, when notes are shared, `notes` |
| `POST /api/sessions/{sessionId}/recompile` | Rebuild the replay of a failed build from the raw log (202). Any other status is 409 `Only a failed build can be rebuilt.` |
| `DELETE /api/sessions/{sessionId}` | Delete one session (not while recording or compiling) |

`GET /health` (no sign-in): `{status: "ok"|"degraded"|"down", database, diskFreeBytes, diskLowThresholdBytes, compileQueue, lastBackupUtc}`.
200 unless the database is unreachable (503, `status: "down"`). `degraded`: free disk below twice the reserve, a backup older than 26 h, or
a queued/compiling session stuck.

**Share settings** are owned by the frontend: the backend stores them as an opaque `jsonb` object
(the project template `shareDefaults`, and a copy per link, `shareSettings`), checks only that
the value is a JSON object of at most 16 KB, and returns it verbatim as JSON.

**Scene names.** Every scene response carries `displayName` (set by renaming) and `unityName`,
the scene's name inside Unity. `unityName` is read from the uploaded GLB's JSON chunk
(`scenes[scene ?? 0].name`, trimmed, at most 200 characters) on every new version; a GLB without
one never fails the upload.

**Session responses.** The list and the detail share these fields: `status`, `endedCleanly`,
`durationSeconds`, `objectCount`, `spawnCount`, `keyframeCount`, `replaySizeBytes`,
`rawLogSizeBytes`, the scene version (`sceneVersion`, null while that version has not been
uploaded), `errorMessage`, per-level log counts (`infoLogCount`, `warningLogCount`,
`errorLogCount`, set when the session compiles) and `activity`. The detail adds `projectId`,
`lastActivityUtc`, `connectionCount`, `compilerVersion`, `compiledAtUtc` and the counters the
client reports in `EndSession`: `deltaPromotions`, `rotationWidenings`, `hardClamps`,
`droppedEvents`.

**`activity`** is the session's glyph, computed by the compiler (`Compiler/SessionActivity.cs`,
`SessionCompiler.Version` 4) and stored as JSON on the session. It is null until the session is
Ready. Every position is a fraction of the session's duration, 0 to 1, rounded to 4 decimals:

```json
{
  "bins":     [0.0, 0.31, "... 48 numbers"],
  "errors":   [0.12, 0.5],
  "warnings": [0.3],
  "spawns":   [0.01, 0.02],
  "gaps":     [[0.4, 0.45], [0.7, 0.706]]
}
```

- `bins`: keyframe activity in 48 equal time buckets, `sqrt(count / maxCount)`, so 0 to 1. A
  keyframe is a fitted key time of a position, rotation or scale track, which is what the replay
  file contains.
- `errors`, `warnings`, `spawns`: where the Error logs, Warning logs and Spawn events fall.
- `gaps`: `[start, end]` spans with no data: a data gap (given a width of 0.006 so it is visible),
  or a disconnect until the next reconnect. A disconnect within 0.05 of the end is the normal
  end, not a gap.
- A session with no duration has 48 zero bins and empty lists.

Delete endpoints return `{ "deletedVersions", "deletedSessions", "freedBytes" }`.

**Audit log.** Every deletion, key rotation, recording pause or resume, sharing change, account change and admin action writes a row
to the `AuditEvents` table: time (`AtUtc`), user, action, the target and what changed (`Detail`), in the same transaction as the change.
Actions: `scene.delete`, `scene.version.delete`, `scene.archive.delete`, `session.delete`, `session.pin`, `session.share`, `session.share.reset`,
`session.share.settings`, `session.retention.delete`, `project.rename`, `project.delete`, `project.recordKey.rotate`, `project.uploadKey.rotate`,
`project.recording.pause`, `project.recording.resume`, `project.share.defaults`, `project.notifications`, `account.password.change`,
`account.email.request`, `account.email.change`, `account.signout.everywhere`, `account.export`, `account.delete`, `admin.login`,
`admin.settings`, `admin.user.invite`, `admin.user.reinvite`, `admin.user.limits`, `admin.user.suspend`, `admin.user.unsuspend`,
`admin.user.delete`, `admin.job.retry`. The admin reads it at `GET /api/admin/audit`; or with `psql`:

```bash
docker compose exec db psql -U moodyblues -d moodyblues \
  -c 'SELECT * FROM "AuditEvents" ORDER BY "AtUtc" DESC LIMIT 50;'
```

## Backup and restore

`./deploy.sh backup` writes one **age-encrypted** archive, `backups/moodyblues-<UTC timestamp>.tar.age`, holding

- `db.dump`: `pg_dump --format=custom` of the database (accounts, projects, scenes, sessions, audit log);
- `files.tar.gz`: the `scenes` and `sessions` volumes (uploaded GLBs, raw logs, replays).

The archives hold emails and password hashes, so nothing unencrypted is ever kept or uploaded: without
`MOODYBLUES_BACKUP_AGE_RECIPIENT` the command refuses to run. The stack keeps running; the database is dumped first, so a
recording that writes files during the backup leaves at worst files the database does not know about. The plain pieces exist
only in a mode-700 staging folder that is removed on exit.

Steps of one run: dump, archive, encrypt to the recipient, optionally `rclone copy` to `MOODYBLUES_BACKUP_REMOTE`
(for example an Oracle Object Storage remote created with `rclone config`; a failed upload fails the run), prune local copies
to the 7 newest plus the newest of each of the 4 latest ISO weeks, and finally write the time to `backups/status/last-backup`.
The script emails nothing: the backend reads that file (mounted read-only at `/app/backup-status`) and emails the admin when it is
older than 26 hours; `/health` turns `degraded` and the admin overview shows `lastBackupUtc`.

**Set up** (once; nothing here is done by the repo):

```bash
age-keygen -o identity.txt          # keep identity.txt OFF the server (password manager, another machine)
# put the "Public key: age1..." line into backup.env on the server:
echo 'MOODYBLUES_BACKUP_AGE_RECIPIENT=age1...' >  backup.env
echo 'MOODYBLUES_BACKUP_REMOTE=oci-backup:moodyblues' >> backup.env   # optional
# install age (and rclone for the remote), then the nightly timer:
sudo cp deploy/moodyblues-backup.service deploy/moodyblues-backup.timer /etc/systemd/system/   # edit User and paths first
sudo systemctl daemon-reload && sudo systemctl enable --now moodyblues-backup.timer
```

Without the private key a backup cannot be opened: losing it loses the backups.

**Restore** into a stack (local drill, a new machine, or the server itself) replaces everything stored there:

```bash
export MOODYBLUES_BACKUP_AGE_IDENTITY=/path/to/identity.txt
./deploy.sh restore backups/moodyblues-<timestamp>.tar.age     # (or an archive fetched with rclone copy)
```

It decrypts, creates the containers and volumes if needed, restores the database with `pg_restore --clean`, replaces the
scene and session files (ownership handed to the `app` user, UID 1654) and starts the backend, which applies any newer migrations.
Keep `.env` with the backups: without `MOODYBLUES_DB_PASSWORD` the database cannot be opened, a different
`MOODYBLUES_KEY_ENCRYPTION_SECRET` makes stored project keys unreadable until rotated, and a different `MOODYBLUES_JWT_SECRET`
only signs everyone out.

**Restore drill** (do it after setting up, and now and then): on a development machine with the same `.env`,
`./deploy.sh start`, then `./deploy.sh restore <last night's archive>`. Sign in, open a recent session in the studio and play
it, open a scene, and check `docker compose logs backend` for errors. Then `./deploy.sh wipe` if the machine should be empty again.

## Account and admin API

All JSON is camelCase; the dashboard sends `X-MoodyBlues-Client` on every non-GET request.

### Account (`/api/account`, signed in)

| Route | Purpose |
|---|---|
| `GET /api/account` | The account with its effective limits and current usage |
| `PUT /api/account/password` | `{ currentPassword, newPassword }` |
| `POST /api/account/email` `{ newEmail, password }`, `POST /api/account/email/verify` `{ newEmail, code }` | Change the email: a code is sent to the new address, then verified |
| `POST /api/account/sign-out-everywhere` | Revoke every refresh token and rotate the security stamp |
| `GET /api/account/export` | A zip: `account.json` (account, projects, scenes, versions, session metadata), every scene's GLB and every ready session's replay. No keys, share tokens or raw logs |
| `POST /api/account/delete` | `{ password, confirmEmail }`: delete the account and everything it owns |
| `PATCH /api/projects/{id}` `{name}`, `POST /api/projects/{id}/delete {confirmName}` | Rename / delete a project |
| `PUT /api/sessions/{id}/pin {pinned}` | Pinned sessions are exempt from retention |

### Admin API (`/api/admin`, the admin only)

Every route answers 403 to anyone but the configured admin, re-checks the role in the database on each request, is rate limited (120
per minute per client) and audited. Deleting an account and changing settings need the admin's password in the body (a wrong one is 403).

| Route | Purpose |
|---|---|
| `GET /overview` | Storage breakdown, disk, account counts, projects, scenes, uploads, queues, `lastBackupUtc` |
| `GET /users`, `GET /users/{id}` | Accounts with usage and limits |
| `POST /users` `{email}` | Invite an address (works while registration is closed): a 72-hour code emailed to the person, who sets a password and accepts the terms through `POST /auth/invite/accept` |
| `POST /users/{id}/reinvite` | Fresh invitation for an account that never accepted the terms (409 otherwise) |
| `PUT /users/{id}/limits` | Per-account limit overrides (null = use the default, 0 = unlimited) |
| `POST /users/{id}/suspend`, `.../unsuspend` | Suspend (with a reason; live recordings are closed) / restore |
| `POST /users/{id}/delete` | Delete an account and its data (admin password in the body) |
| `GET /settings`, `PUT /settings` | Registration open/closed and the default limits (admin password in the body for the update) |
| `GET /jobs` | Queued, compiling and failed sessions; scenes whose processing failed |
| `POST /jobs/sessions/{id}/retry`, `POST /jobs/scenes/{projectId}/{sceneId}/{hash}/retry` | Retry a failed compile / scene processing |
| `GET /audit` | The audit log |

**Retention** (`retentionDays`, 0 = keep forever) is a default in the admin settings and a per-account override. A daily job deletes unpinned
Ready/Failed sessions older than it, after emailing the owner (one email per run listing the sessions that come due within 7 days; a session is
deleted only once it was warned about at least 5 days earlier).

**Alerts.** The admin address gets an email (each kind at most once per 6 hours) when free disk drops below twice the reserve, a compile or scene
processing fails, or the last backup is older than 26 hours.

## Storage formats

Paths in the database are relative to `MOODYBLUES_SCENES_DIR` / `MOODYBLUES_SESSIONS_DIR`, and
everything is keyed by the project's ID (`{projectId:N}` is the GUID without dashes):

```
{ScenesDir}/{projectId:N}/{sceneId}/{hash}/      one scene version: the uploaded GLB
                                                 (raw-*.glb.gz), registry.json,
                                                 optimized.glb.br
{SessionsDir}/{projectId:N}/{sessionId:N}/       one session: raw.mblog (raw.mblog.br once
                                                 compiled), replay.mbr.br
```

- **Raw log** (`raw.mblog`): the 8-byte magic `MBRAWv02`, then records
  `[u8 kind][u32 length][i64 receivedUnixMs][u32 connection][payload]`. It is the only format
  read. It is appended to while the session records; after a successful compile the worker
  stores it brotli-compressed as `raw.mblog.br`, removes the plain file and updates
  the session row (path and size). Recompiles read either form (by extension). A sealed
  session never accepts a connection again, so the writer only ever sees the plain file.
- **Replay file** (`replay.mbr.br`): format 3, brotli-compressed (quality 11), documented in
  `Compiler/ReplayFileWriter.cs`: a header and object/event/log tables, then one section of
  varint-coded tracks (times, values and segment-scaled tangents on integer grids) covering the whole session.
  The session row keeps the stored size (`replaySizeBytes`) and the decoded size, which is what
  `X-MoodyBlues-Decoded-Length` reports.
  - The fitter's tolerance is the surface distance plus `QuantizationAllowance` (default 1.0)
    times the wire's worst-case per-sample error (half a quantization step on each axis, as a
    vector; for rotation, sqrt(3) x the component step as an angle), so it does not key
    quantization noise.
  - Object kinds are 0 scene, 1 spawned, and 2 spawned part: a child of a spawned object that the
    viewer animates inside the clone.
  - The header does not carry the session's activity or counters; those are columns on the
    session row.
  - `SessionCompiler.Version` (now 4) is stored on each session as `compilerVersion`.
- **Database:** one EF Core migration, `Initial`, applied at startup (`Database.MigrateAsync`). A database created by an earlier
  (since squashed) migration history does not upgrade: reset it (`./deploy.sh wipe`) or restore into an empty one.

## Project layout

```
src/MoodyBlues.Backend/
  Program.cs                 host setup, DI, middleware, /health, endpoint mapping
  Config/ServerConfig.cs     every infrastructure setting, from MOODYBLUES_* environment variables (limits live in the database: Data/AppSettings.cs)
  Config/StartupChecks.cs    refuses an unsafe configuration (default secrets or no SMTP over https, no trusted proxy, `*` CORS, bad admin settings)
  Common/                    Hashing (Sha256Hex), Limits (effective per-account limits), PathSegments (ID validation),
                             RateLimits, SecurityHeaders (response headers), AcceptEncoding, WorkSignal
  Data/                      EF Core entities and context (User, Project, Scene, SceneRevision,
                             Session, refresh tokens, audit events), IngestAccess (key lookup by
                             kind, connection string), ProjectKeys (key material),
                             IngestKeyProtector, AppSettings and UserLimits (limits), StorageQuota, ProjectUsage, AuditLog
  Migrations/                the single EF Core migration (Initial), applied at startup
  Admin/                     /api/admin, AdminBootstrap (the admin account from the environment), metrics, usage snapshots
  Account/                   /api/account (password, email change, export, deletion)
  Monitoring/                HealthReport (/health), AlertService (emails to the admin), BackupStatus
  Auth/                      registration, login (and its throttle), email codes, refresh
                             tokens, cookies and CSRF check, JWT, password hashing
  Email/                     email queue and background sender (SMTP, or the console log), templates
  Projects/                  /api/projects; ProjectAccess (the "project owned by the caller,
                             else 404" check shared by project, scene and session routes)
  Ingest/                    /connection, /handshake, /scenes/check, /stream; IngestScenes (request
                             validation, "is an upload needed" for /scenes/check, upload URL), open-connection
                             tracking, stream tokens
  Scenes/                    scene upload, dashboard scene routes, versions and deletion, object
                             registry; SceneRevisions (does this version exist)
  Scenes/Processing/         background registry build and gltf-transform optimization
  Sessions/                  dashboard session routes, share links, notes, retention job
  Compiler/                  raw log -> replay: reconstruction, curve fitting, replay file writer,
                             SessionActivity (the glyph), coordinate conversion, worker
  Protocol/                  wire decoder (v4), event types, dequantization (symmetric signed quantizers)
  Storage/                   file locations, raw log reader/writer, the free-disk guard
  Logging/                   console logging, exception handling
tests/MoodyBlues.Backend.Tests/   xUnit tests (EF Core InMemory, endpoint handlers called directly)
Dockerfile, docker-entrypoint.sh, docker-compose.yml, deploy.sh
```
