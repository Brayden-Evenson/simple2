# Simple2

A small .NET 10, OpenRouter-only RAG backend with verified email accounts, live email access grants, private saved conversations, and administrator-managed documents. ASP.NET Core Identity and the application share one SQLite database. Retrieval is brute-force cosine similarity, not a vector database.

**Status:** backend implemented and tested; `Simple2.Client` and client tests are frontend-owned and are not present yet. The API runs independently. UI routes return `503/client_not_built` until the standalone Blazor WebAssembly client is added. The opt-in hosting test uses a temporary real WASM fixture when Client is absent; that is hosting evidence, **not completed UI integration**. See [BACKEND_HANDOFF.md](BACKEND_HANDOFF.md) and [verification results](docs/VERIFICATION.md).

This is a fresh application, not a port or parity implementation of `_simple` or the parent application. There is **no automatic migration** of accounts, documents, or JSON indexes. Re-upload documents.

## Build and run

Install a fully serviced **.NET 10 SDK and ASP.NET Core runtime (10.0.15 or newer servicing patch)**. `global.json` selects .NET 10 and permits installed feature-band updates; NuGet packages are pinned. No Node build, separate frontend server, database service, or WASM workload is needed for ordinary builds (no AOT).

From this directory:

```powershell
dotnet restore Simple2.slnx
dotnet build Simple2.slnx
# First time only; never overwrite a populated .env:
if (!(Test-Path .env)) { Copy-Item .env.example .env }
# Edit the ignored .env: real OpenRouter key/models and your default grant emails.
dotnet run --project src/Simple2.Server
```

The development launch profile sets `ASPNETCORE_ENVIRONMENT=Development`. The host listens on `http://localhost:5000` (or `PORT`). `GET /api/auth/me` returns `{ "user": null }` before login. Do not run the Client dev server separately. Native `--urls` / `ASPNETCORE_URLS` overrides `PORT`.

The host loads `.env` from its content root or the enclosing `Simple2.slnx` root; published deployments put `.env` beside the server. Unrelated ancestor applications' `.env` files are not searched. Relative private paths are relative to that root. **Environment variables and command-line settings override `.env`.** Quoted values and full-line comments are supported; no shell expansion. A populated `.env` is never committed or published. When reusing local provider configuration, preserve the existing key and model values; do not replace them with example placeholders or copy unrelated legacy settings.

### First administrator and email

1. Before the **first database initialization**, set `DEFAULT_WHITELISTED_ADMIN_EMAILS` to an address you control; optionally add default Regular addresses. Empty lists are allowed, but no Admin grant produces a startup warning.
2. Start the host. Migrations and the default-grant seed run automatically. Grants do **not** create accounts, passwords, or confirmed-email flags.
3. Register that email with your own password, receive and confirm its email, then log in. Pending accounts can log in, but cannot use chat or Admin until confirmed and granted.
4. Once the frontend exists, use its Login/verification/Admin screens. Until then, use the [JSON API](docs/API.md) with a cookie jar and CSRF header. Confirmation is a **POST**, never a state-changing GET.

Development defaults to private pickup mail (`data/mail/*.eml`). Open the MIME email locally, follow its trusted `/verify-email?userId=...&code=...` link, and complete the confirmation POST. Do not serve pickup mail over HTTP or paste tokens into logs/issues. With no frontend yet, POST the captured `userId` and `code` using the same API CSRF flow; do not edit `EmailConfirmed` to bypass it.

For actual delivery, configure `EMAIL_TRANSPORT=Smtp`, `SMTP_HOST`, `SMTP_FROM`, and the server's credentials. Choose `StartTls` (usually port 587) or `SslOnConnect` (usually 465). Certificate validation is enabled; plaintext SMTP and certificate bypasses are not supported. Set `PUBLIC_BASE_URL` to the externally trusted HTTPS **origin**, with no path, query, fragment, or userinfo. Links never use the request Host header. Confirmation tokens last 24 hours, do not sign in the account, and do not bypass approval. Delivery failures retain newly registered accounts; resend can recover.

**Production rejects pickup transport**, missing/unsafe public URLs, and invalid SMTP settings. Actual SMTP delivery and the frontend's browser flows still require operator/manual acceptance; automated tests use controlled private pickup.

## Configuration

The familiar settings are retained:

| Setting | Meaning / default |
| --- | --- |
| `PORT` | Loopback HTTP listener, `5000`; native ASP.NET URLs take precedence. |
| `OPENROUTER_API_KEY` | Server-only credential; required for nonempty-corpus model operations. Missing configuration gives a safe service error. |
| `CHATBOT_MODEL` | OpenRouter model ID; default `openai/gpt-4o-mini`. Set your chosen model explicitly. |
| `EMBEDDING_MODEL` | OpenRouter model ID; default `openai/text-embedding-3-small`. |
| `RAG_SOURCE_COUNT` | Default `5`, range 1–100. Existing valid values, including 50, are supported. |
| `DOCUMENT_UPLOAD_FILE_LIMIT` | Optional positive integer: maximum files per selection in Admin → Documents, including subfolders. Unset or blank means unlimited. Restart the server after changing it. |
| `DATA_DIRECTORY` | Private directory, default `data`; database is `simple2.db`. |
| `DEFAULT_WHITELISTED_USER_EMAILS` | Comma-separated initial Regular grants; default empty. |
| `DEFAULT_WHITELISTED_ADMIN_EMAILS` | Comma-separated initial Admin grants; default empty. |

**Default lists are first-initialization seeds only.** Values are trimmed, validated, Identity-normalized, and deduplicated; Admin wins overlaps. Both lists and a durable `DefaultAccessSeeded` marker commit in one transaction. No existing Admin is demoted by initial upserts. Once the marker exists, changing `.env` does not re-grant removed emails, promote demoted defaults, or add newly listed emails. Use the Admin UI/API after setup. A fresh database seeds from the then-current lists again. Invalid addresses cause a setting-specific startup error without printing the addresses.

Only a few additional server settings are used:

| Setting | Meaning / default |
| --- | --- |
| `PUBLIC_BASE_URL` | Trusted external HTTPS origin; required in Production. Development/Test defaults to `http://localhost:PORT`; HTTP must be loopback. |
| `EMAIL_TRANSPORT` | `Pickup` in Development/Test, `Smtp` in Production. Production never falls back to pickup. |
| `SMTP_FROM` | Sender address; required for real delivery; dev default `noreply@localhost.test`. |
| `SMTP_HOST`, `SMTP_PORT` | SMTP host and port (`587`). |
| `SMTP_SECURITY` | `StartTls` (default) or `SslOnConnect`. |
| `SMTP_USERNAME`, `SMTP_PASSWORD` | Both configured or both empty (for a trusted authenticated relay). Keep private. |
| `EMAIL_PICKUP_DIRECTORY` | Development/Test only; default `DATA_DIRECTORY/mail`. |
| `DATA_PROTECTION_DIRECTORY` | Persistent cookie/token keys; default `DATA_DIRECTORY/keys`. |
| `OPENROUTER_TIMEOUT_SECONDS` | Per provider request, `60`, range 5–120. |

All private directories must be outside both server and client `wwwroot`. Put custom private paths outside the repository, or add explicit ignore rules; `.gitignore` protects known defaults, not arbitrary operator-selected directories. Protect them using the service account's filesystem permissions; keys are not encrypted at rest by this application. Unix directories are created owner-only. Set restrictive Windows ACLs yourself. Do not configure private paths inside a frontend/static-asset tree. Configuration is never exposed in Contracts or client assets.

### Rate limits

Simple2 reads these settings from `.env` at startup. Omitted settings use the defaults below. Counts must be positive integers and durations must be 1–86,400 seconds. Restart the server after changes. These settings do not affect OpenRouter or reverse-proxy limits.

| Scope | Count setting (default) | Duration setting in seconds (default) |
| --- | --- | --- |
| Session and CSRF reads, shared per IP | `RATE_LIMIT_SESSION_READ_PERMITS` (120) | `RATE_LIMIT_SESSION_READ_WINDOW_SECONDS` (60) |
| Public auth requests, per IP | `RATE_LIMIT_PUBLIC_AUTH_PERMITS` (30) | `RATE_LIMIT_PUBLIC_AUTH_WINDOW_SECONDS` (60) |
| Chat sends, per user | `RATE_LIMIT_CHAT_SEND_PERMITS` (20) | `RATE_LIMIT_CHAT_SEND_WINDOW_SECONDS` (60) |
| Document indexing (file or pasted text), per user | `RATE_LIMIT_UPLOAD_PERMITS` (5) | `RATE_LIMIT_UPLOAD_WINDOW_SECONDS` (600) |
| Registration and verification resend, shared per normalized email | `RATE_LIMIT_VERIFICATION_EMAIL_PERMITS` (3) | `RATE_LIMIT_VERIFICATION_EMAIL_WINDOW_SECONDS` (900) |
| Login attempts, per normalized email | `RATE_LIMIT_LOGIN_EMAIL_PERMITS` (10) | `RATE_LIMIT_LOGIN_EMAIL_WINDOW_SECONDS` (900) |
| Identity lockout after failed passwords, per account | `RATE_LIMIT_LOGIN_LOCKOUT_ATTEMPTS` (5) | `RATE_LIMIT_LOGIN_LOCKOUT_SECONDS` (900) |

## Security and privacy model

- Exactly two grant levels: **Regular** (own chat/history) and **Admin** (Regular plus document/access management). Grants may precede registration. No separate role whitelist survives removing the main grant.
- Every protected API request reads the existing user, confirmation state, and **current database grant**. Revocation/demotion affects existing cookies on the next request. Re-granting restores access to retained history.
- Email/password only. Passwords use Identity hashing and require **12–256 characters with uppercase, lowercase, a digit, and a symbol**. Unique normalized email is enforced in SQLite. By default, five bad passwords lock an account for 15 minutes; public IP/email throttles have non-enumerating errors. No remember-me option.
- Fixed eight-hour session; no sliding renewal. Production cookie is host-only `__Host-Simple2.Session`, HttpOnly, Secure, SameSite=Lax, path `/`. Development/Test uses `Simple2.Development.Session`, and HTTP is restricted to loopback. Logout clears the cookie. Unknown/deleted users or invalid security stamps cannot use old cookies.
- Obtain `GET /api/auth/csrf`, then send its `requestToken` as **`X-CSRF-TOKEN` on every POST/PUT/PATCH/DELETE**, including auth, confirmation, and multipart upload. Refresh after login/logout. Missing/invalid headers return `400/csrf_invalid` before parsing uploads. `X-SimpleChat-Request`, caller IDs, roles, histories, and source arrays are not authority.
- Admin self-removal/demotion is forbidden. A short serialized SQLite transaction also protects the last Admin grant tied to an existing confirmed account; unregistered/unverified Admin grants do not count as replacements.
- Conversations are owner-scoped for everyone, including Admin. Non-owned and missing IDs are both 404 after access checks. Unwhitelisting does not delete accounts, chats, or citations.
- Protected/session JSON has `Cache-Control: no-store`; APIs use JSON errors, not login redirects. Unknown `/api/*` routes never return the SPA. Verification responses use `Referrer-Policy: no-referrer`; no third-party assets are needed. Request-URL diagnostics are disabled to avoid logging confirmation queries. Apply the same query/body/header redaction to reverse-proxy/access/APM logs.

### Saved data and OpenRouter disclosure

Successful chat responses mean the question, answer, UTC timestamps, source excerpts, and version are already committed together. Failed/timed-out/cancelled sends before commit save neither half. A stable `clientRequestId` recovers a committed response without another model call; stale tabs must reload. Only the last 12 saved messages are sent as context, each clipped to 8,000 characters.

Document indexing sends extracted text to OpenRouter embeddings. Questions are embedded; retrieved passages and recent history are sent to OpenRouter chat completions. These requests have provider cost and are subject to the provider/model's data policies. **Data already sent cannot be recalled by revoking access.** No credentials/model requests run in the browser. No streaming or background saves.

In **Admin → Documents**, choose individual files or choose a folder in a browser that supports folder selection. The queue includes files in subfolders, but documents are indexed by filename, not folder path. The optional selection limit counts all files returned by the picker, including unsupported files. Files are uploaded individually; per-file limits and upload throttling still apply.

Uploads support TXT/Markdown (UTF-8 or BOM-detected Unicode), DOC, DOCX, and text-based PDF. Limits: **10,000,000 bytes/file**, 250,000 extracted characters, name 1–120 characters; questions 1–4,000 characters. DOCX ZIP expansion/XML are bounded and external entities prohibited. DOC/PDF parsers run in short-lived extraction subprocesses with a 30-second deadline, GC heap cap, and working-set monitoring; no credentials are passed. This is bounded parsing, not a general OS sandbox or job system. No Office/macros/external programs are executed. Encrypted, corrupt, image-only, oversized, and unsupported files are rejected. Originals use private random temporary paths when necessary and are cleaned in `finally`; only text chunks and vectors are retained normally. After an unclean termination, remove abandoned private `DATA_DIRECTORY/tmp` contents with the host fully stopped.

Deleting a document removes its chunks/vectors from **future retrieval**, not from saved answers. Saved assistant source snapshots retain the document ID/name, numbered excerpt, and original text without a live-document FK. Deleting a conversation cascades its owner's messages. There is no automatic retention expiry, account deletion, or historical redaction API; database backups also retain deleted data until separately expired. Administrators cannot browse other users' chats through the API, but operators with DB/filesystem access can read stored application data.

Embedding model/dimension changes return `409/embedding_model_mismatch`; delete and re-upload the corpus to reindex. Saved conversations/citations remain. There is no legacy JSON import or automatic cross-model conversion.

## Tests

Normal tests use isolated temporary SQLite databases, independent cookie containers, DP keys, private pickup, and **explicitly simulated provider responses** for structural/failure cases:

```powershell
dotnet test Simple2.slnx --filter 'Category!=LiveOpenRouter&Category!=PublishHosting'
# Or dotnet test Simple2.slnx: expensive opt-in suites are explicitly reported skipped.
dotnet list src/Simple2.Server package --vulnerable --include-transitive
```

Real OpenRouter acceptance is separate, opt-in, and **costs a small nonzero amount**. It uses the existing key/model values, a tiny distinctive fictional fixture, real cited answers, history after OS-process restart, model-change handling, deletion/snapshot retention, and a real invalid-key failure. Data/keys/mail are temporary and deleted; normal data directories are untouched. No credentials, questions, excerpts, or provider bodies are printed.

```powershell
# Use exported OPENROUTER_API_KEY, CHATBOT_MODEL, EMBEDDING_MODEL, or opt into
# reading ONLY those provider settings (+ RAG_SOURCE_COUNT) from the existing file:
$env:SIMPLE2_RUN_LIVE_TESTS = '1'
$env:SIMPLE2_LIVE_ENV_FILE = '../_simple/.env'
dotnet test tests/Simple2.Server.Tests --filter 'Category=LiveOpenRouter'
Remove-Item Env:SIMPLE2_RUN_LIVE_TESTS
Remove-Item Env:SIMPLE2_LIVE_ENV_FILE
```

Bash equivalent:

```bash
SIMPLE2_RUN_LIVE_TESTS=1 SIMPLE2_LIVE_ENV_FILE=../_simple/.env \
  dotnet test tests/Simple2.Server.Tests --filter 'Category=LiveOpenRouter'
```

An explicitly requested live run **fails** if credentials/models are missing; a skipped normal run is not a live success. The legacy file is only read with explicit opt-in and never modified/copied.

Publish/hosting smoke (can take time on first WASM runtime download):

```powershell
$env:SIMPLE2_RUN_PUBLISH_TESTS = '1'
dotnet test tests/Simple2.Server.Tests --filter 'Category=PublishHosting'
Remove-Item Env:SIMPLE2_RUN_PUBLISH_TESTS
```

It builds/publishes the real Client if present, otherwise generates a minimal real WASM fixture **outside the Client tree**, then starts Development and Production processes. It checks framework JS/WASM, direct UI routes, JSON API 404s, private-file exclusion, and secret canaries. Production HTTP in this test simulates a trusted loopback TLS proxy; it does not weaken production HTTPS checks. This does not prove browser UI/session UX, which must be accepted with the actual frontend and SMTP setup.

## Migrations, recovery, and deployment

Run **one host process / one replica** with local persistent SQLite storage. Conversation locks and abuse limits are process-local. Multi-instance/serverless/network-share database deployments are not supported. Use the framework-dependent deployment below; the bounded extraction worker needs the `dotnet` host and server runtime files. Single-file, native AOT, and trimmed server deployments are not supported.

EF migrations are checked in. Normal startup applies them and then seeds defaults once. Optional explicit database preparation (does not seed grants):

```powershell
dotnet tool restore
dotnet ef database update --project src/Simple2.Server
# Review pending changes during development:
dotnet ef migrations has-pending-model-changes --project src/Simple2.Server
```

Back up first and stop the host for schema/recovery operations. To bootstrap **only if no Admin grant exists**:

```powershell
dotnet run --project src/Simple2.Server -- --bootstrap-admin admin@example.com
```

The command migrates/initializes, creates or promotes that email grant, and exits. It refuses when **any** Admin grant already exists. It never creates a user, password, or confirmed email. Normal first setup uses the two default-list settings, not this command. **Password reset/self-service recovery, email changes, profile editing, account deletion, external logins, and JWT/refresh tokens are not included.** There is no shared/default password or hidden login bypass; retain working Admin access and mail delivery. Losing all usable Admin credentials while Admin grants remain requires an operator's controlled recovery/backup procedure, not an unauthenticated API.

After frontend handoff:

```powershell
powershell -File scripts/register-client.ps1
# Or: dotnet sln Simple2.slnx add src/Simple2.Client/Simple2.Client.csproj --solution-folder src
#     dotnet sln Simple2.slnx add tests/Simple2.Client.Tests/Simple2.Client.Tests.csproj --solution-folder tests
dotnet publish src/Simple2.Server -c Release -o .artifacts/publish
```

The Server conditionally references `src/Simple2.Client` when present and serves its standalone WASM assets, with UI-only fallback for `/`, `/login`, `/verify-email`, `/chat`, `/chat/{guid}`, `/admin`. Unknown non-UI paths are not rewritten to the SPA. Never deploy the temporary hosting fixture as the application.

For Production, set `DOTNET_ENVIRONMENT=Production`, configure SMTP and HTTPS `PUBLIC_BASE_URL`, set persistent absolute `DATA_DIRECTORY` and `DATA_PROTECTION_DIRECTORY` paths **outside the publish/static tree**, then run:

```powershell
dotnet /path/to/publish/Simple2.Server.dll --urls http://127.0.0.1:5000
```

Put a TLS reverse proxy on the **same machine** in front of loopback Kestrel, or configure native ASP.NET Core HTTPS certificates/URLs. The proxy must overwrite client-supplied forwarded headers and supply the real client IP plus `X-Forwarded-Proto: https`. Only the framework's loopback trusted proxies/networks are accepted. For a remote proxy, explicitly configure its known address/network in `ForwardedHeadersOptions`; never enable blanket trust (`ASPNETCORE_FORWARDEDHEADERS_ENABLED=true`). Non-HTTPS production requests fail as JSON rather than redirecting APIs. Production cookies are `__Host-` Secure and HSTS is enabled. Do not expose the loopback backend directly; restrict network access, upload sizes, and proxy timeouts (indexing can take up to three minutes).

Keep DB and DP keys across restarts/deploys. With the host **fully stopped**, back up the entire private data directory (including any SQLite WAL/SHM sidecars) plus any externally configured key directory; protect/encrypt backups and store configuration/secrets separately. Do not copy a live `.db` alone. Restore the matching complete stopped snapshot and keys, fix ownership/ACLs, then start one compatible host. Losing DP keys invalidates existing cookies and confirmation links. Expire private pickup/temp files and backups according to your operational retention policy, not by publishing them.
