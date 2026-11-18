# Frontend tests

Run commands from the `simple2/` root. The Client references Contracts only; these tests do not add test tools or provider settings to the browser application.

## Fast tests (no email/provider/browser setup)

```powershell
dotnet test tests/Simple2.Client.Tests -c Release --filter 'Category!=Browser&Category!=BrowserLiveOpenRouter'
```

This runs **53** bUnit/service cases with controlled contract-shaped HTTP. It checks session/loading/guards, CSRF on all mutation types, token refresh, 204/errors/throttling, login validation/duplicate submits/password clearing, generic registration, verification/query lifecycle, private-state clearing, chronological pagination, authoritative sends/replays/reconciliation, stale responses, file limits/sequential partial retries, access semantics, and keyboard/focus attributes. It is not evidence of real authentication/cookies, SMTP, or a live model call.

All normal frontend + backend tests together:

```powershell
dotnet test Simple2.slnx -c Release --filter 'Category!=Browser&Category!=BrowserLiveOpenRouter&Category!=LiveOpenRouter&Category!=PublishHosting'
```

Plain `dotnet test Simple2.slnx` also works: the four expensive opt-in categories are explicitly skipped unless enabled. Missing prerequisites in an **enabled** live suite fail rather than count as a live success.

## Real browser + real backend, without model calls

The browser suites start isolated Kestrel processes, private SQLite/keys/pickup mail, and the **actual WASM app**. They do not use the bUnit fake handler, normal application data, shared accounts, or backend test impersonation. Confirmation links come from backend-generated private pickup mail and are followed through the UI. Browser contexts own cookies; request/header/body/token logging, tracing, and video are not enabled.

The default Windows channel is installed **Microsoft Edge** (`msedge`). On other platforms install the matching Chromium through Playwright after building:

```powershell
dotnet build tests/Simple2.Client.Tests -c Release
# Only if not using an existing supported Edge/Chrome channel:
pwsh tests/Simple2.Client.Tests/bin/Release/net10.0/playwright.ps1 install chromium
# Set to chromium for the installed Playwright browser, or chrome/msedge as appropriate:
$env:SIMPLE2_BROWSER_CHANNEL = 'chromium'

$env:SIMPLE2_RUN_BROWSER_TESTS = '1'
dotnet test tests/Simple2.Client.Tests -c Release --filter 'Category=Browser'
Remove-Item Env:SIMPLE2_RUN_BROWSER_TESTS
```

On Windows with Edge already installed, omit the installation and channel override. Linux may also need Playwright's documented OS dependencies (`install --with-deps chromium`). This is test tooling only; ordinary builds/runs need no Node tooling or browser download.

Bash equivalent using a preinstalled channel:

```bash
SIMPLE2_RUN_BROWSER_TESTS=1 SIMPLE2_BROWSER_CHANNEL=msedge \
  dotnet test tests/Simple2.Client.Tests -c Release --filter 'Category=Browser'
```

The non-live suite deliberately leaves the provider unconfigured. It proves real empty-corpus durable exchanges, not grounded RAG. It tests registration/limited sessions/approval, default Admin vs Regular, ownership isolation, New chat/history, deliberate lost **post-commit** response + same-ID retry, real stale-tab conflict, safe upload failure, promotion/demotion/revocation, default-grant restart persistence, logout failure/retry, HttpOnly browser cookies, no persistent browser state/service worker, 390px overflow, and keyboard/focus behavior.

## Real browser + real OpenRouter (small nonzero cost)

This separate suite indexes a tiny fictional fixture through the UI and real OpenRouter embeddings, asks a grounded question with sources, restarts the host, follows up using saved history, logs out/in, deletes the indexed document, and verifies retained private source snapshots. No mocked model success stands in for this test. Mail still uses private pickup; it does **not** prove real mailbox SMTP delivery.

Export server-only `OPENROUTER_API_KEY`, `CHATBOT_MODEL`, and `EMBEDDING_MODEL`, or explicitly opt into reading only those settings plus `RAG_SOURCE_COUNT` from the existing ignored file:

```powershell
$env:SIMPLE2_RUN_BROWSER_LIVE_TESTS = '1'
$env:SIMPLE2_BROWSER_LIVE_ENV_FILE = '../_simple/.env'
dotnet test tests/Simple2.Client.Tests -c Release --filter 'Category=BrowserLiveOpenRouter'
Remove-Item Env:SIMPLE2_RUN_BROWSER_LIVE_TESTS
Remove-Item Env:SIMPLE2_BROWSER_LIVE_ENV_FILE
```

```bash
SIMPLE2_RUN_BROWSER_LIVE_TESTS=1 SIMPLE2_BROWSER_LIVE_ENV_FILE=../_simple/.env \
  dotnet test tests/Simple2.Client.Tests -c Release --filter 'Category=BrowserLiveOpenRouter'
```

Paths in `SIMPLE2_BROWSER_LIVE_ENV_FILE` resolve relative to the Simple2 root. Credentials/models are passed to isolated server process environments only, never browser configuration. No populated configuration is written or copied. Temporary test data is removed on completion.

## Published WASM browser acceptance

This additionally tests optimized/trimmed **published** assets rather than development static-asset manifests. The fixture stays in Development for safe pickup mail and loopback cookies; use the backend's separate Production publish suite and real deployment acceptance for production HTTPS/SMTP behavior.

```powershell
dotnet publish src/Simple2.Server -c Release --artifacts-path .artifacts/frontend-build -o .artifacts/frontend-publish
$env:SIMPLE2_BROWSER_PUBLISHED_DIRECTORY = '.artifacts/frontend-publish'
$env:SIMPLE2_RUN_BROWSER_TESTS = '1'
dotnet test tests/Simple2.Client.Tests -c Release --filter 'Category=Browser'
# The live suite can use this same published directory with the live settings above.
Remove-Item Env:SIMPLE2_BROWSER_PUBLISHED_DIRECTORY
Remove-Item Env:SIMPLE2_RUN_BROWSER_TESTS
```

To run both browser categories against that publish in Bash:

```bash
SIMPLE2_BROWSER_PUBLISHED_DIRECTORY=.artifacts/frontend-publish \
SIMPLE2_RUN_BROWSER_TESTS=1 SIMPLE2_RUN_BROWSER_LIVE_TESTS=1 \
SIMPLE2_BROWSER_LIVE_ENV_FILE=../_simple/.env \
  dotnet test tests/Simple2.Client.Tests -c Release \
  --filter 'Category=Browser|Category=BrowserLiveOpenRouter'
```

The backend-owned publish/hosting smoke check now also uses this real Client automatically:

```powershell
$env:SIMPLE2_RUN_PUBLISH_TESTS = '1'
dotnet test tests/Simple2.Server.Tests -c Release --filter 'Category=PublishHosting'
Remove-Item Env:SIMPLE2_RUN_PUBLISH_TESTS
```

Optional `SIMPLE2_BROWSER_SCREENSHOT_DIRECTORY` writes a few screenshots of fictional test conversations/Admin screens for visual review. Leave unset normally; never choose a public/static directory. No confirmation-link, token, password, or real user/corpus screenshot is captured. Browser fixtures do not install analytics, third-party UI assets, or persistent context profiles.

See [`../../FRONTEND_HANDOFF.md`](../../FRONTEND_HANDOFF.md) for recorded results and unresolved real SMTP/deployment gates.
