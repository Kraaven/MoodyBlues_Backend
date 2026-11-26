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
./deploy.sh backup    # database dump + scene/session files into ./backups/<timestamp>/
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
MOODYBLUES_CORS_ORIGIN=https://your-dashboard.example.com,http://localhost:5173
# Optional: Lax when the dashboard is on the same site as the API (see "Dashboard sign-in")
# MOODYBLUES_COOKIE_SAMESITE=Lax
```

`MOODYBLUES_CORS_ORIGIN` must list exact origins (scheme, host and port, no path). `*` is refused
at startup, because the dashboard sends cookies. A `MOODYBLUES_JWT_SECRET` shorter than 32 bytes
is refused too.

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
(see "Who can send data") then has the form `https://mbk_...@your-domain.example.com`.

**Cloudflare and idle connections.** Cloudflare resets a WebSocket whose server side stays
silent for about a minute, even while the game is streaming to it. The server therefore sends a
one-byte `KeepAlive` message down every `/stream` connection every 10 seconds
(`MOODYBLUES_STREAM_HEARTBEAT_SECONDS`). The game ignores it.

**Rate limiting behind Cloudflare.** With `MOODYBLUES_TRUST_FORWARDED_HEADERS=true` (set in
compose), rate limits key on Cloudflare's `CF-Connecting-IP` header, falling back to
`X-Forwarded-For`. This is safe only while the backend can be reached solely through the proxy.

### Running locally without Docker

Start a Postgres with a `moodyblues` role and database (`docker compose up -d db` does that), then:

```bash
dotnet run --project src/MoodyBlues.Backend
```

It listens on `http://localhost:8765`. The Unity Editor allows plain HTTP, so a connection string
with `http://` can point at it directly.

### Configuration

Everything is optional except where a deployment needs it (see `.env` above).

| Variable | Default | Meaning |
|---|---|---|
| `MOODYBLUES_HOST` | `localhost` | Bind address (`0.0.0.0` in Docker) |
| `MOODYBLUES_PORT` | `8765` | Listen port, for HTTP and the WebSocket |
| `MOODYBLUES_PUBLIC_HOST` | `MOODYBLUES_HOST` | Host handed to clients in `webSocketUrl` and `sceneUploadUrl` |
| `MOODYBLUES_PUBLIC_SCHEME` | `http` | `https` behind a TLS proxy, which makes the URLs `wss://` and `https://` |
| `MOODYBLUES_PUBLIC_PORT` | `MOODYBLUES_PORT` | Port handed to clients; left out of URLs when it is the scheme's default |
| `MOODYBLUES_DB_CONNECTION` | local `moodyblues` database | Postgres connection string |
| `MOODYBLUES_SCENES_DIR` | `data/scenes` | Scene files |
| `MOODYBLUES_SESSIONS_DIR` | `data/sessions` | Session raw logs and replay files |
| `MOODYBLUES_JWT_SECRET` | insecure dev value | Signs dashboard access tokens. **Set it in production** (32+ bytes); the server warns at startup if it is the default and refuses a shorter one |
| `MOODYBLUES_CORS_ORIGIN` | `http://localhost:5173` | Comma-separated exact dashboard origins; `*` is refused |
| `MOODYBLUES_ACCESS_TOKEN_MINUTES` | `15` | Lifetime of the `mb_access` cookie |
| `MOODYBLUES_REFRESH_TOKEN_DAYS` | `14` | Lifetime of the `mb_refresh` cookie; each refresh issues a new one |
| `MOODYBLUES_COOKIE_SAMESITE` | `None` over https, `Lax` over http | SameSite of both cookies: `None`, `Lax` or `Strict`. `None` on plain http falls back to `Lax` (browsers reject it) |
| `MOODYBLUES_SMTP_HOST` | unset | SMTP server for verification and reset emails. Unset: the emails (with their codes) are written to the server log instead |
| `MOODYBLUES_SMTP_PORT` | `587` | SMTP port |
| `MOODYBLUES_SMTP_USER`, `MOODYBLUES_SMTP_PASSWORD` | unset | SMTP credentials (no login when the user is unset) |
| `MOODYBLUES_SMTP_FROM` | `MoodyBlues <no-reply@PUBLIC_HOST>` | From header, for example `MoodyBlues <no-reply@example.com>` |
| `MOODYBLUES_SMTP_SECURITY` | `starttls` | `starttls`, `ssl` (implicit TLS, usually port 465) or `none` |
| `MOODYBLUES_TRUST_FORWARDED_HEADERS` | off | Trust `X-Forwarded-*` and `CF-Connecting-IP` (proxy deployments only) |
| `MOODYBLUES_STREAM_INACTIVITY_TIMEOUT_SECONDS` | `30` | Close a `/stream` connection that delivers no valid message for this long |
| `MOODYBLUES_STREAM_HEARTBEAT_SECONDS` | `10` | Interval of the server's KeepAlive on `/stream` |
| `MOODYBLUES_RECONNECT_GRACE_SECONDS` | `60` | How long a dropped recording waits for its game to reconnect before it is compiled |
| `MOODYBLUES_COMPILE_TIMEOUT_MINUTES` | `10` | One compile is stopped (and the session marked Failed) after this long |
| `MOODYBLUES_OPTIMIZER_SCRIPT` | `/opt/optimize-scene/optimize-scene.mjs` | Scene optimizer script (run with `node`; `tools/optimize-scene` in the repo) |
| `MOODYBLUES_OPTIMIZER_MEMORY_MB` | `2048` | Heap limit for the optimizer (Node) process |

**Quotas** (0 turns one off):

| Variable | Default | Limit |
|---|---|---|
| `MOODYBLUES_MAX_SCENE_UPLOAD_MB` | `512` | One scene upload, measured after decompression |
| `MOODYBLUES_MAX_REVISIONS_PER_SCENE` | `200` | Stored versions per scene, current and archived |
| `MOODYBLUES_MAX_CONCURRENT_SESSIONS` | `50` | Recordings in progress per project (`MaxConcurrentSessionsPerProject`) |
| `MOODYBLUES_MAX_SESSION_MB` | `512` | Raw log size of one recording; the stream is closed when it is reached |
| `MOODYBLUES_MAX_SESSION_MINUTES` | `360` | Length of one recording, from its handshake |
| `MOODYBLUES_MAX_STORAGE_GB` | `20` | All scene and session files of one project (`MaxStoragePerProjectBytes`) |

---

## How a recording flows

1. **Handshake.** The game calls `POST /handshake` with the project's ingest key, which creates a
   session in **Recording** and returns a WebSocket URL and a secret stream token.
2. **Scene check and upload.**
   - `POST /scenes/check` (or the handshake) says whether this scene version (its hash) is stored.
   - If not, the Unity editor (at build time or from the MoodyBlues menu) or the game uploads it to
     `POST /scenes/{sceneId}`.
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

**Who can send data.** Every Unity-facing HTTP call carries the project's **ingest key** in
`X-MoodyBlues-Ingest-Key`, and the key alone says which project the data is for. Everything is
keyed by the project's ID (a GUID): scenes, sessions, storage paths and dashboard routes.

- The user copies one **connection string** from the project page, `https://mbk_<key>@<public
  host>`, built from `MOODYBLUES_PUBLIC_SCHEME`, `MOODYBLUES_PUBLIC_HOST` and
  `MOODYBLUES_PUBLIC_PORT`. Unity splits it into the server address and the key.
- The key (`mbk_` + 256 random bits) is created with the project. The database keeps its SHA-256
  (unique index, used for the lookup) and an AES-256-GCM encrypted copy (`IngestKeyEncrypted`), so
  the dashboard can show the connection string at any time. The encryption key is derived from
  `MOODYBLUES_JWT_SECRET`. Changing that secret leaves every key working, but the dashboard can no
  longer decrypt them: `connectionString` comes back null and the owner has to rotate.
- `POST /api/projects/{id}/ingest-key` replaces the key; the old one stops working at once.
  Rotation is in the audit log.
- It allows uploads only; no dashboard route accepts it. It ships inside game builds, so treat
  it as extractable. The quotas above limit what a leaked key can cost, and rotating it shuts the
  leak.

## Unity-facing API

Errors common to all of these: **401** missing, wrong or rotated ingest key (the body says
which).

### `GET /connection`

The editor's *Test Connection*. Returns `{ "projectName": "..." }` for a valid key, 401
otherwise. Read-only, rate-limited like the other ingest routes.

### `POST /handshake`

```json
{ "sceneId": "...", "sceneHash": "<64 hex>", "sessionId": "<client GUID>" }
```

```json
{ "webSocketUrl": "wss://host/stream", "streamToken": "...", "sceneUploadRequired": true, "sceneUploadUrl": "https://host/scenes/{sceneId}?sceneHash=..." }
```

- **Too many recordings in progress for the project:** 429.
- **Retries:** a retried handshake with the same `sessionId` reuses the session and issues a new
  token; the old token stops working.

### `POST /scenes/check`

```json
{ "sceneId": "...", "sceneHash": "<64 hex>" }
```

```json
{ "sceneUploadRequired": true, "sceneUploadUrl": "https://host/scenes/..." }
```

Same validation and rate limit as the handshake. It doesn't create a session.

### `POST /scenes/{sceneId}?sceneHash=...`

- **Body:** the `.glb`, usually with `Content-Encoding: gzip`. An optional
  `X-MoodyBlues-Skipped-Meshes: <n>` header reports meshes a runtime export couldn't read; the
  dashboard shows it as a warning on that version.
- **Versions are immutable.** Uploading a hash that is already stored returns 200 and changes
  nothing.
- **A new hash becomes the scene's current version,** and the previous ones are archived. Its
  waiting sessions are queued.
- **Storage:** each upload writes its own file under `{ScenesDir}/{projectId:N}/{sceneId}/{hash}/`
  (`N` is the GUID without dashes), so concurrent uploads of the same hash can't replace each
  other's file.
- **Errors:** 401/404 as above, 400 not a GLB, 413 too large, 507 version or storage quota
  reached.

The upload is processed in the background (`Scenes/Processing/`):
1. The **object registry** (`registry.json`) is built from the GLB's `extras.objectId` nodes,
   with node-count, depth and cycle limits, because the GLB is untrusted input.
2. `tools/optimize-scene/optimize-scene.mjs` (Node, with `@gltf-transform/*` pinned in its
   `package.json`) produces a meshopt/KTX2 `optimized.glb` for the viewer: dedup, weld, prune of
   unused data, textures resized to at most 2048 px and encoded as KTX2 (ETC1S; UASTC for
   normal, occlusion and metallic-roughness maps; needs the `ktx` tool from KTX-Software), then
   meshopt compression. The node hierarchy, node transforms and every node's `extras` are left
   alone because replays address nodes individually: no instancing, flattening, joining,
   palette or simplification, empty leaf nodes are kept, and vertex positions are not
   quantized (that would rewrite node transforms). A gzipped copy, `optimized.glb.gz`, is
   written next to it. If optimization fails, the raw upload is served instead.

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
  Script never sees either. A `Bearer` header is still accepted, for tools.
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
- **Email codes.** Registration and password reset use a 6-digit code, valid 10 minutes, dead
  after 5 wrong guesses, replaced by a newer one, and not re-sent within 60 s of the last (the
  client still gets the same 202). Only an HMAC of the code is stored, keyed from
  `MOODYBLUES_JWT_SECRET`. A registration holds the chosen password's hash until the code is
  entered, so no account exists before the address is proven. Emails are queued and sent by a
  background service, so a slow or failing SMTP server never slows or fails a request.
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
| `POST /auth/register` | `{ email, password }`. Emails a 6-digit code; no account exists yet. Always 202 `{ email, resendAfterSeconds: 60 }` (400 only for an invalid email or a password outside 8 to 1024 characters). An address that already has an account gets an "account exists" email instead of a code. Rate limited: 5 per 10 minutes per client |
| `POST /auth/register/verify` | `{ email, code }`. Creates the account and signs in: sets the cookies and returns `{ userId, email }`. 400 `That code is wrong or has expired. Request a new one.` otherwise |
| `POST /auth/login` | `{ email, password }`: sign in; sets the cookies and returns `{ userId, email }`. 401 for a wrong password or an unknown email |
| `POST /auth/password/forgot` | `{ email }`. Emails a reset code if the account exists. Always 202 `{ email, resendAfterSeconds: 60 }`. Same rate limit as register |
| `POST /auth/password/reset` | `{ email, code, newPassword }`. Sets the password, signs every other browser out (all refresh tokens are revoked), signs this one in and returns `{ userId, email }`. 400 with the message above for a wrong code, or for a bad password length |
| `POST /auth/refresh` | New cookie pair from `mb_refresh`; 401 if it is missing, expired or revoked. Returns `{ userId, email }` |
| `POST /auth/logout` | Revokes the refresh token and clears both cookies (204) |
| `GET /auth/me` | The signed-in user: `{ userId, email }` |
| `GET /api/projects`, `POST /api/projects` | List / create projects. Creating one issues its first ingest key. Both carry `ingestKeyPrefix` and `ingestKeyCreatedAtUtc` |
| `POST /api/projects/{projectId}/ingest-key` | Replace the ingest key: `{ connectionString, ingestKeyPrefix, ingestKeyCreatedAtUtc }`. The old key stops working |
| `GET /api/projects/{projectId}` | A project and its scenes (each with its current version number), `connectionString` for Unity (null only when the stored key cannot be decrypted; rotate to get a new one) and `shareDefaults` (the share-settings template, an object or null) |
| `PUT /api/projects/{projectId}/share-defaults` | `{ "settings": object \| null }` sets (or clears) the project's template for share-viewer settings: `{ settings }`. New public links copy it; existing links are not changed. 400 unless the settings are a JSON object of at most 16 KB. Audited |
| `GET /api/projects/{projectId}/scenes/{sceneId}` | The scene: `projectId`, current version, archived versions (newest first, with session counts and sizes), and the number of sessions waiting for an un-uploaded version |
| `PATCH /api/projects/{projectId}/scenes/{sceneId}` | Rename (`{ "displayName": "..." }`; empty or null clears it, so the scene shows its `unityName` again) |
| `DELETE /api/projects/{projectId}/scenes/{sceneId}` | Delete the scene: closes its live recordings, then removes every version, session and file |
| `DELETE /api/projects/{projectId}/scenes/{sceneId}/versions/{n}` | Delete one archived version and its sessions (the current version can only go with the scene: 409) |
| `DELETE /api/projects/{projectId}/scenes/{sceneId}/archive` | Delete every archived version and their sessions |
| `GET /api/projects/{projectId}/scenes/{sceneId}/file?hash=` | A version's GLB (optimized if available); without `hash`, the current version. The optimized file is sent as its pre-gzipped copy (`Content-Encoding: gzip`, `Vary: Accept-Encoding`, no byte ranges) when the request accepts gzip. Every response carries `X-MoodyBlues-Decoded-Length` (the GLB size after decoding; CORS-exposed), since `Content-Length` is the gzip size. The same goes for `GET /api/share/{token}/scene` |
| `GET /api/projects/{projectId}/scenes/{sceneId}/sessions` | Sessions, newest first. `?version=n` filters to one version (404 if it does not exist); `?awaitingScene=true` to sessions waiting for their scene |
| `GET /api/sessions/{sessionId}` | Session details: recording health counters and log counts, `isPublic`, `shareToken` and `shareSettings` (the link's viewer settings, an object or null) |
| `GET /api/sessions/{sessionId}/replay` | The compiled replay file, stored brotli-compressed: sent as is with `Content-Encoding: br` when the request accepts br, otherwise decompressed on the fly. `Vary: Accept-Encoding`; `X-MoodyBlues-Decoded-Length` carries the decoded size (CORS-exposed) |
| `PUT /api/sessions/{sessionId}/sharing` | `{ "isPublic": bool }` turns the public link on or off: `{ isPublic, shareToken }`. The token is created the first time it goes public and kept while private. A session that goes public with no `shareSettings` yet gets a copy of the project's `shareDefaults` (possibly none) |
| `PUT /api/sessions/{sessionId}/share-settings` | `{ "settings": object \| null }` sets (or clears) this link's viewer settings: `{ settings }`. Same validation as the project template (a JSON object, at most 16 KB, else 400). Audited |
| `POST /api/sessions/{sessionId}/sharing/reset` | Issue a new share token (the old link stops working): `{ isPublic, shareToken }` |
| `GET /api/share/{token}` | Anonymous (rate limited, 404 unless the session is public): `{ session, projectName, sceneName, sceneVersion, settings }`. `session` is the session detail without `projectId`, `isPublic`, `shareToken` and `shareSettings`; `sceneName` is the scene's display name, else its Unity name, else its id; `settings` is the link's settings, else the project's `shareDefaults`, else null |
| `GET /api/share/{token}/replay` | Anonymous: the session's replay file, served like the owner route above |
| `GET /api/share/{token}/scene` | Anonymous: the GLB of the version the session was recorded in |
| `POST /api/sessions/{sessionId}/recompile` | Rebuild the replay of a failed build from the raw log (202). Any other status is 409 `Only a failed build can be rebuilt.` |
| `DELETE /api/sessions/{sessionId}` | Delete one session (not while recording or compiling) |

`GET /health` (no sign-in) returns `{ "status": "ok" }` when the database answers, 503 otherwise.

**Share settings** are owned by the frontend: the backend stores them as an opaque `jsonb` object
(the project template `shareDefaults`, and a copy per link, `shareSettings`), checks only that
the value is a JSON object of at most 16 KB, and returns it verbatim as JSON.

**Scene names.** Every scene response carries `displayName` (set by renaming) and `unityName`,
the scene's name inside Unity. `unityName` is read from the uploaded GLB's JSON chunk
(`scenes[scene ?? 0].name`, trimmed, at most 200 characters) on every new version; a GLB without
one never fails the upload. At startup a background service fills it, once, for scenes that
predate the field.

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

**Audit log.** Every deletion (scene, version, archive, session) and every ingest key rotation
writes a row to the `AuditEvents` table: time (`AtUtc`), user, action (`scene.delete`,
`scene.version.delete`, `scene.archive.delete`, `session.delete`, `project.ingestKey.rotate`),
the target and what was removed (`Detail`). It is saved in the same transaction as the change. There
is no API or UI for it; query it with `psql`:

```bash
docker compose exec db psql -U moodyblues -d moodyblues \
  -c 'SELECT * FROM "AuditEvents" ORDER BY "AtUtc" DESC LIMIT 50;'
```

## Backup and restore

`./deploy.sh backup` writes `backups/<UTC timestamp>/` next to the repo:

- `db.dump`: `pg_dump --format=custom` of the database (accounts, projects, scenes, sessions, audit log);
- `files.tar.gz`: the `scenes` and `sessions` volumes (uploaded GLBs, raw logs, replays).

The stack keeps running. The database is dumped first, so a recording that writes files during
the backup leaves at worst files the database does not know about. Both files hold user data and
password hashes: the folder is created mode 700, and `backups/` is git-ignored. Copy it off the
machine (a backup on the same disk does not survive the disk), for example from a nightly cron
job:

```
0 3 * * * cd /path/to/MoodyBlues_Backend && ./deploy.sh backup && rsync -a backups/ backup-host:moodyblues/
```

Old backups are not deleted automatically.

**Restore** (replaces everything currently stored):

```bash
cd /path/to/MoodyBlues_Backend
B=backups/<timestamp>

docker compose stop backend                       # nothing may write while restoring
docker compose exec -T db pg_restore -U moodyblues -d moodyblues --clean --if-exists --no-owner < $B/db.dump

BACKEND=$(docker compose ps -aq backend)
docker run --rm --volumes-from "$BACKEND" -v "$PWD/$B":/backup alpine \
  sh -c 'rm -rf /app/data/scenes/* /app/data/sessions/* && tar xzf /backup/files.tar.gz -C /app/data && chown -R 1654:1654 /app/data'

docker compose start backend                      # migrations apply any newer ones
```

The `chown` hands the restored files to the `app` user, which the server runs as (UID 1654 in the
.NET base image; check with `docker compose run --rm --no-deps --entrypoint id backend app`).
Nothing fixes ownership at startup, so without it the backend cannot write to restored files.
On a new machine, run `./deploy.sh` once first (with the same `.env`) so the volumes and
containers exist, then restore. Keep `.env` with the backups: without
`MOODYBLUES_DB_PASSWORD` the database cannot be opened, and a different `MOODYBLUES_JWT_SECRET`
only signs everyone out.

## Storage formats

Paths in the database are relative to `MOODYBLUES_SCENES_DIR` / `MOODYBLUES_SESSIONS_DIR`, and
everything is keyed by the project's ID (`{projectId:N}` is the GUID without dashes):

```
{ScenesDir}/{projectId:N}/{sceneId}/{hash}/      one scene version: the uploaded GLB,
                                                 registry.json, optimized.glb,
                                                 optimized.glb.gz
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
  - `SessionCompiler.Version` (now 4) is stored on each session as `compilerVersion`; recompile
    older sessions to update them (replay format 2 files from before format 3 are not readable and must be recompiled).
- **Database:** five EF Core migrations, `Initial`, `SessionSharing` (public share links),
  `OptimizedGzipSize`, `SessionReplayDecodedSize` and `ShareSettingsAndUnityName`,
  applied at startup. Dumps from before `Initial` was squashed do not restore onto it; use
  `./deploy.sh wipe` for a clean start.

## Project layout

```
src/MoodyBlues.Backend/
  Program.cs                 host setup, DI, middleware, /health, endpoint mapping
  Config/ServerConfig.cs     every setting and quota, from MOODYBLUES_* environment variables
  Common/                    Hashing (Sha256Hex), PathSegments (ID validation), RateLimits,
                             SecurityHeaders (response headers), WorkSignal
  Data/                      EF Core entities and context (User, Project, Scene, SceneRevision,
                             Session, refresh tokens, audit events), IngestAccess (key lookup,
                             connection string), IngestKeyProtector, StorageQuota, AuditLog
  Migrations/                the EF Core migrations (Initial, SessionSharing, OptimizedGzipSize, SessionReplayDecodedSize, EmailVerificationCodes, ...), applied at startup
  Auth/                      registration, login, email codes, refresh
                             tokens, cookies and CSRF check, JWT, password hashing
  Email/                     email queue and background sender (SMTP, or the console log), templates
  Projects/                  /api/projects; ProjectAccess (the "project owned by the caller,
                             else 404" check shared by project, scene and session routes)
  Ingest/                    /connection, /handshake, /scenes/check, /stream; IngestScenes (request
                             validation, "is an upload needed", upload URL), open-connection
                             tracking, stream tokens
  Scenes/                    scene upload, dashboard scene routes, versions and deletion, object
                             registry; SceneRevisions (does this version exist)
  Scenes/Processing/         background registry build and gltf-transform optimization
  Sessions/                  dashboard session routes
  Compiler/                  raw log -> replay: reconstruction, curve fitting, replay file writer,
                             SessionActivity (the glyph), coordinate conversion, worker
  Protocol/                  wire decoder (v4), event types, dequantization (symmetric signed quantizers)
  Storage/                   file locations, raw log reader/writer
  Logging/                   console logging, exception handling
tests/MoodyBlues.Backend.Tests/   xUnit tests (EF Core InMemory, endpoint handlers called directly)
Dockerfile, docker-entrypoint.sh, docker-compose.yml, deploy.sh
```
