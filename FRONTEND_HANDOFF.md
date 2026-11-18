# Frontend implementation and integration handoff

Implemented `../_simple2/FRONTEND_PLAN.md` in this `simple2/` application, against the existing backend and `Simple2.Contracts` without contract changes. The planning repository, `_simple`, populated configuration, and normal application data were not modified.

## Delivered

- `.NET 10` standalone Blazor WebAssembly in `src/Simple2.Client/`, served by the **existing single ASP.NET Core host**. Client references Contracts only; no Server/Identity/EF/RAG reference, Node build, independent frontend server, component framework, or service worker.
- Neutral session discovery; in-memory CSRF on every mutation; principal-bound token refresh after login/logout; centralized 204/JSON/field/error/throttling/network handling. No automatic mutation replay on auth/CSRF failure. Cookies remain browser-managed and same-origin.
- Login/register, generic registration/resend instructions, password clearing, verification/approval pending screens, explicit access recheck, safe email-link POST/query cleanup, and honest failed-logout handling. No nonfunctional password-recovery link.
- Active-only Chat and active-Admin-only navigation/routes. A 401, identity change, revocation, or demotion cancels/discards protected responses and clears protected state. A 403 shows a neutral access recheck before choosing the pending/Regular/Admin UI, rather than briefly redirecting a demoted Admin through Login.
- Durable owner-scoped chat/history via the server: conversation and chronological message pagination, earlier-page scroll preservation, direct conversation links, New chat separate from deletion, inline deletion confirmation, draft retention, saved plain-text answers, and expandable historical source snapshots.
- One GUID per logical send; ambiguous retry retains the exact ID/question; committed responses are authoritative and de-duplicated; busy/stale/request-ID conflicts have distinct recovery. Replays always rediscover current metadata/version. Route/account cancellation prevents late responses from appearing in another chat. A slow old history list cannot overwrite the first-question title after a successful send.
- Admin Documents and Email access subtabs. File and folder selections validate shared limits and the optional `DOCUMENT_UPLOAD_FILE_LIMIT` cap, index sequentially, retain individual failures, stop on throttling, and never automatically resubmit successes. Paste-text indexing is included. Document deletion explicitly preserves historical excerpt copies.
- Email grant upsert/promotion/demotion/removal, grant-vs-account explanation, self-change disabling, destructive/demotion confirmations, normalized list refresh, actionable `admin_safety` handling, and first-initialization-only defaults guidance.
- Responsive, dependency-free styling, semantic landmarks/labels/status/errors, encoded text, keyboard-scrollable messages/excerpts, native source disclosures, mobile history disclosure, keyboard Admin tabs, reduced-motion support, and inline confirmations with Cancel focus/Escape/focus restore.

The backend-owned `scripts/register-client.ps1` registered Client and Client.Tests in `Simple2.slnx`. No other backend-owned implementation/configuration files were changed. Packages match the backend's ASP.NET Core **10.0.15** pin.

## Run and use

From this directory, use the existing backend setup and private server configuration described in the root README:

```powershell
dotnet restore Simple2.slnx
dotnet build Simple2.slnx -c Release
dotnet run --project src/Simple2.Server
```

Open the host's origin (normally `http://localhost:5000`). Do **not** start a separate Client server. Existing backend static-asset wiring now discovers the real Client automatically.

1. Register on `/login`, confirm the email link, then sign in. Signing in before confirmation is allowed but remains limited. A configured grant alone never creates or verifies an account.
2. Pending verified users choose **Check access again** after an Admin grants access. Active users open Chat; Admin users additionally see Admin, but cannot inspect another user's conversations.
3. The first question creates a saved conversation. **New chat** leaves saved history intact. Ctrl/Cmd+Enter submits; plain Enter remains multiline. If a send outcome is uncertain, use **Check saved messages** or **Retry same question** rather than starting a duplicate logical send.
4. Admin uploads/indexes documents or pastes text, and manages email grants on the second subtab. Removing a document changes future answers, not historical excerpts; removing access retains accounts/history.
5. Private development pickup mail is only for development/test. Opening a confirmation link loads the UI, removes its query, and POSTs confirmation with CSRF; it does not sign in or switch accounts.

Chat is saved on this server. Extracted text, questions, retrieved passages, and recent context are sent to OpenRouter. The browser receives no provider credentials or environment defaults. There is no browser transcript/credential persistence or protected offline cache.

## Verification recorded for this implementation

| Check | Result |
| --- | --- |
| Release solution build | Passed, 0 warnings / 0 errors. |
| Frontend component/service suite | **53 passed**, no failures; controlled contract-shaped HTTP, explicitly not live-provider evidence. |
| Normal backend suite | **126 passed**, no failures. |
| Real-browser/real-host suite | **1 passed**, not skipped; browser-managed cookies, Identity, SQLite, and private pickup, with an intentionally unconfigured provider/real empty-corpus exchanges. |
| Real-browser + real OpenRouter suite | **1 passed**, not skipped; actual upload/embedding, grounded answer/citation, contextual follow-up, restart, logout/login, document deletion, retained sources, and Admin ownership denial. |
| Both browser suites against the optimized **published Client** | **2 passed**, not skipped, in addition to the development-host runs. Published test host uses Development solely for private pickup mail. |
| Backend publish/hosting suite with the actual Client | **1 passed**, not skipped; Development and published Production UI routes/framework WASM, JSON API fallback boundaries, private-file exclusion, and static secret canaries. |
| Client and Client.Tests vulnerable-package audit | No known vulnerable packages reported by configured NuGet sources. |
| Narrow/keyboard visual pass | Headless Edge at 390px and 1280px, screenshot review, no horizontal overflow, native source keyboard disclosure, multiline/send shortcut, history Escape/focus, Admin arrow-key tabs, inline confirmation Cancel/Escape/focus restore. Not a full assistive-technology/device audit. |

The real-browser suite also deliberately discards an actual **post-commit** response and checks that retry sends the same request ID and produces one saved pair; exercises a real two-tab version conflict without silently resending; proves unverified/unapproved/Regular/Admin navigation and guessed-owner 404s; tests promotion/demotion/revocation in existing tabs, failed upload, failed/successful logout, and default grant removal/demotion surviving an OS-process restart. Browser storage and service-worker registrations remain empty. Component tests additionally exercise busy/provider/timeout-shaped failures, request-ID conflicts, old replay versions, cancellation, partial upload failures, duplicate submits, query lifecycle duplication, pagination, and late-account/route/panel responses.

Live tests read **only** selected provider settings from the explicitly opted-in existing `_simple/.env` into isolated server process environments. They neither print/copy credentials nor change that file. All DB/key/mail directories are private and temporary, then removed; normal/legacy databases and corpus are untouched. No traces/videos or token-bearing screenshots are captured. Optional screenshots contain fictional test fixtures only and live outside the repository.

Toolchain used: SDK 10.0.401, installed shared runtime 10.0.12, ASP.NET NuGet packages 10.0.15, bUnit 2.15.2, Playwright 1.65.0 with system Edge on Windows. Use the fully serviced .NET runtime required by the backend README for deployment; successful tests do not upgrade the installed runtime.

Exact repeatable commands and browser installation options are in [`tests/Simple2.Client.Tests/README.md`](tests/Simple2.Client.Tests/README.md).

## Remaining release gates / backend README contribution

**Actual SMTP delivery to a real mailbox is not accepted here.** Browser tests receive real backend-generated confirmation messages through private pickup, not SMTP. Operators must supply a recipient/SMTP configuration and confirm delivery, HTTPS/proxy/cookie behavior on the deployment, storage ACLs, backups, and a fully serviced production runtime. These are not claimed complete by the UI/provider fixtures. Server-side SMTP implementation was left unchanged.

The backend-owned root README, `BACKEND_HANDOFF.md`, and `docs/VERIFICATION.md` were intentionally not raced/rewritten. Their old “Client absent / hosting fixture only” status statements are now historical. Suggested root README updates for its owner:

- Describe the app as the implemented same-origin Blazor WASM + ASP.NET Core application, not API-only; link this handoff and frontend test commands.
- Remove `503/client_not_built`/temporary fixture statements for the normal implemented checkout; keep missing-Client behavior as a diagnostic note if useful.
- Replace the “once the frontend exists” onboarding instructions with the UI steps above. Retain development pickup vs real SMTP distinctions, all server deployment/security guidance, and deferred password recovery.
- Add the Browser and BrowserLiveOpenRouter opt-in categories and published-browser commands. Preserve the distinction between component fixtures, real server empty-corpus acceptance, real OpenRouter acceptance, and unresolved real-mail/deployment acceptance.

No streaming, feedback, OCR/video, social login, password-reset/profile editor, conversation search/rename/sharing, model/key editor, legacy migration, or independent frontend deployment was added.
