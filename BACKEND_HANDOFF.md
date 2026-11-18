# Backend → frontend handoff

Backend implementation is in this sibling `simple2/` directory. No legacy application files or frontend-owned implementation files were modified. The authoritative plan remains `../_simple2/BACKEND_PLAN.md`; the implemented contract matches its endpoints and DTO shapes.

## Ready paths

- `Simple2.slnx`
- `src/Simple2.Contracts/ApiContracts.cs` — `Simple2.Contracts` DTOs, requests, roles, access states, public limits.
- `src/Simple2.Contracts/EnumJsonConverters.cs` — exact string enums, including default HttpClient serialization; numeric/wrong-case roles are rejected.
- `src/Simple2.Server/` — cookie/CSRF/auth/access, SMTP/private pickup, migrations, document ingestion, real OpenRouter RAG, owner-scoped durable history, same-origin WASM host.
- `tests/Simple2.Server.Tests/` — structural/security tests, opt-in real-provider and publish-hosting suites.
- `docs/API.md` — endpoint/error/retry reference and safe sample responses.

No `Simple2.Client` or `Simple2.Client.Tests` exists at this handoff. Frontend owns those paths. The Server's conditional `ClientProject` reference discovers the Client once it exists. Ask backend to register the projects, or run the backend-owned `scripts/register-client.ps1`; it only adds projects that are present. Do not reference Server from Client. Client references Contracts only.

## Integration notes (no contract changes)

- Import `Simple2.Contracts`; DTO records use PascalCase C# properties and camelCase JSON. All enums carry strict JSON converters, so default browser HttpClient JSON handles the exact strings.
- Public limits: `MinimumPasswordLength`, `MaximumPasswordLength`, `MaximumEmailLength`, `MaximumDocumentNameLength`, `MaximumDocumentCharacters`, `MaximumFileBytes`, `MaximumQuestionCharacters`, `MaximumConversationTitleLength`, `DefaultPageSize`, `MaximumPageSize`, `SupportedFileExtensions`.
- Small extra convenience DTOs: `CsrfDto`, `CredentialsRequest`, `ResendVerificationRequest`, `ConfirmEmailRequest`, `PutAccessGrantRequest`, `CreateDocumentRequest`, `SendMessageRequest`, `ApiError`. They do not add API fields.
- Start through the Server (one origin). Discover `me` plus `csrf`; retain the request token only in memory. Every mutation needs `X-CSRF-TOKEN`, including multipart. Refresh CSRF after login/logout. The legacy custom request header is ignored.
- Login creates a limited session even when confirmation/approval is pending. Role may be `Admin` while access is `verificationRequired`; navigation must require active access too.
- Unknown JSON input fields are rejected. Do not send role/user IDs/history/sources/remember-me as authority. Conversations are always private even from Admin.
- Public auth: 30 attempts/IP/minute; verification registration/resend combined: 3/normalized email/15 minutes; login: 10/email/15 minutes plus Identity lockout. CSRF/me share 120 reads/IP/minute. Sends: 20/user/minute; indexing: 5/user/10 minutes. Respect 429 Retry-After; do not poll.
- Success is durable. Busy/delete locks, version checks, old committed replay versions, and request-ID conflicts match the plan. Preserve the logical ID/question on ambiguous send failure; refresh before a new send.
- UI-only routes are `/`, `/login`, `/verify-email`, `/chat`, `/chat/{guid}`, `/admin`. Unknown `/api/*` is JSON 404 even with a file extension. Without Client, UI routes explicitly return `503/client_not_built`.
- CSP permits same-origin WASM and inline styles, not inline JS or third-party assets. `Referrer-Policy: no-referrer` is already sent. Capture and remove verification queries in the Client; visiting the GET route never confirms.
- Sources are encoded plain text snapshots; no management endpoint is needed to display them. Admin deletion warning must explain that saved answers retain old excerpts. No raw document download or Regular document catalog exists.
- The two `.env` default lists only seed the first database. Admin wins overlap. Do not label seed rows immutable or reconstruct them on the Client.
- Additional safe errors: `email_unavailable`/503, `provider_not_configured`/503, `provider_invalid_response`/502, `invalid_document`/400, `unsupported_document`/400, `validation_failed`/400. Primary stable access/conflict codes match the plan.
- This workspace's parent Git rules ignore all JSON and `data/`. This root explicitly unignores non-secret SDK/tool/server launch settings and EF source. Coordinate additional non-secret Client JSON paths if needed; never force-add private configuration, keys, mail, or corpus.

## Remaining coordination gates

1. Build and register the actual frontend and client tests; rerun the publish suite, which automatically selects the real Client if present.
2. Exercise browser cookie/CSRF refresh, account/pending states, verification query cleanup, Regular/Admin navigation, uploads, live demotion/revocation, multi-tab conflict/retry, and saved chat reloads against this host.
3. Configure and accept real SMTP delivery. Tests use private pickup, including real-provider tests; they do not prove SMTP delivery to a mailbox.
4. Contribute UI instructions/acceptance results before backend finalizes a combined application release. Root README is backend-owned; no claim of completed frontend/manual acceptance is made here.
