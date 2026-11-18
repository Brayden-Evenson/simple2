# Backend implementation verification

Recorded after executing `../_simple2/BACKEND_PLAN.md`. Application output is in `../simple2/`; the planning repository and `_simple` implementation were not modified. No populated `.env` was created or committed, and no normal/legacy database or corpus was used by the tests.

## Final results

| Check | Result |
| --- | --- |
| `dotnet restore Simple2.slnx` | Passed; pinned .NET packages are 10.0.15. |
| `dotnet build Simple2.slnx -c Release --no-restore` | Passed, **0 warnings / 0 errors**. |
| Normal backend suite, excluding the two opt-in categories | **126 passed, 0 failed**, twice consecutively after the final extraction cleanup fix. |
| Real OpenRouter suite, Release build | **1 passed, 0 failed, not skipped**. |
| WASM publish/hosting suite, Release build | **1 passed, 0 failed, not skipped**. |
| `dotnet ef migrations has-pending-model-changes --project src/Simple2.Server --configuration Release --no-build` | No model changes since the checked-in migration. |
| `dotnet list src/Simple2.Server package --vulnerable --include-transitive` | No known vulnerable packages reported by the configured NuGet sources. |
| Frontend registration script | Runs successfully; explicitly reports both frontend projects absent. |
| Parent-workspace Git ignore audit | Required SDK/tool/launch JSON and EF `Data/` source are explicitly included; private files/build output remain ignored. |

Commands are documented in the root README. The installed test toolchain was SDK **10.0.401**, host/runtime **10.0.12** on Windows, with **10.0.15 NuGet packages**. Tests passing does not update the installed shared runtime: use a fully serviced .NET 10 SDK/runtime (10.0.15 or newer servicing patch) for deployment as instructed in the README.

## What the normal suite covers

- Registration, normalization, unique/duplicate/concurrent accounts, password policy, generic responses, limited sessions, valid/repeated/expired/invalid confirmation links, trusted email origins, resend/IP throttling, SMTP-failure recovery behavior, lockout, logout, fixed cookie expiry/tampering, production cookie flags, and private DP keys.
- Missing/incorrect/transplanted/principal-bound CSRF, required header refresh after login/logout, CSRF discovery throttling, multipart rejection before parsing or provider calls, and the anonymous/unverified/unapproved/Regular/Admin matrix across every protected endpoint.
- Live grant promotion/demotion/revocation with already-issued cookies, pre-registration grants, self/last-confirmed-admin safety, concurrent cross-removals, and default parsing/normalization/Admin precedence. Atomic seed/marker failure rollback and first-initialization-only behavior survive restart and changed lists; no users/passwords/verification flags are seeded.
- Independent owners A/B/Admin, missing/non-owned 404s, bounded deterministic conversation/message pagination, direct links outside the first list page, source snapshots after document deletion, logout/login and host restart persistence, titles/sequences/versioning, and server-owned bounded model context.
- Same-ID replay and original exchange version, ID conflicts, stale/busy sends, delete/send exclusion, lock cleanup, deliberately discarded responses, simulated provider failures, cancellation during generation and after SQL save/before commit, failed DB writes, and failed commits without half-pairs.
- TXT/MD/DOC/DOCX/text-PDF extraction with generated fixtures (including a generated Word 95 OLE document), encrypted/corrupt/image-only/unsupported/oversized files, ZIP/XML/entity/character limits, path/name sanitization, no retained normal temporary originals, embedding batches, metadata/model/dimension consistency, concurrent indexing/deletion, revocation during ingestion, atomic failed ingestion, upload throttling, and strict adapter response validation.
- Production configuration rejection, private storage rejection under both server and client webroots, safe errors, no CORS grant, no-cache/no-referrer headers, legacy route removal, JSON 404s even for unknown API file-like paths, and `.env` precedence/isolation from unrelated ancestor apps.

Provider responses in these structural/failure cases are explicitly simulated; they are not presented as live RAG evidence.

## Real OpenRouter evidence

The opt-in suite read only provider keys/models/source-count settings from `_simple/.env` into isolated **server process environments**, without displaying or copying credentials. It retained the existing model IDs/key and `RAG_SOURCE_COUNT=50`. The initial local run exposed an unnecessarily restrictive source-count bound before any provider call; the supported bounded range is now 1–100 (default 5), preserving that configuration without changing the API contract.

The final Release run performed real OpenRouter embeddings and completions:

1. Registered and confirmed Admin/Regular through the real Identity/HTTP flow using controlled private email pickup.
2. Indexed a tiny, distinctive fictional two-project fixture, asked a grounded question, and asserted the expected fact, numbered citation, and source excerpt.
3. Killed/restarted the OS server process with the same isolated SQLite DB/DP keys; existing cookies, IDs, original timestamps, and source snapshots survived.
4. Asked a pronoun-based follow-up using saved context and checked the correct project's fact/citation; replayed the first ID without a duplicate saved exchange; logged out/in and reloaded history.
5. Restarted with a changed embedding model and verified safe mismatch handling; deleted the fixture and verified saved excerpts remained.
6. Restarted with an intentionally invalid key and observed a **real OpenRouter failure** mapped to safe 502, with no partial indexing. Empty-corpus chat still saved without contacting the provider.

All test DB/key/mail directories were private and temporary, then removed. These calls had small nonzero provider cost. No simulated model success stood in for this suite.

## Hosting evidence and remaining gates

The Release publish suite built real standalone WASM assets and started both Development and published Production hosts. It verified UI direct links, framework JS and native WASM, same-origin serving, JSON API 404s, no environment/database/mail/test/corpus/key files in static output, and secret canaries. Production requests simulated a trusted loopback TLS proxy; production HTTPS enforcement was not disabled.

**No actual `src/Simple2.Client` or `tests/Simple2.Client.Tests` exists yet.** The suite therefore generated a temporary minimal WASM hosting fixture outside frontend-owned paths. This proves host wiring, not the actual application UI, browser cookie UX, accessibility, or end-to-end frontend acceptance. Normal UI routes explicitly return `503/client_not_built` until Client is supplied.

**Actual mailbox SMTP delivery has not been accepted.** A real MailKit TLS SMTP transport and fail-closed production configuration are implemented; automated tests use private pickup and controlled delivery failures. Real delivery needs operator-provided SMTP settings/recipient and manual acceptance.

Pending coordination/manual acceptance remains:

- Register/build the frontend projects and rerun hosting against the actual Client.
- Exercise browser-managed cookies/CSRF, pending/active account routes, verification-query cleanup, Regular/Admin navigation, upload/delete warnings, live demotion/revocation, multi-tab version/retry behavior, and saved chat reloads.
- Confirm real SMTP receipt and the plan's Admin/Regular onboarding scenarios.
- Perform frontend keyboard/mobile/accessibility checks and final deployment-specific HTTPS/proxy/ACL/backup validation.

The backend portion is implemented and validated; the combined application's integration/release gates are **not claimed complete**.
