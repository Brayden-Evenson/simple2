# Simple2 JSON API

One same-origin cookie-authenticated host. DTO source of truth: `src/Simple2.Contracts/ApiContracts.cs`. JSON is camelCase; enums have exact string spellings and reject numeric/wrong-case values. GUID IDs are strings, dates are UTC ISO-8601. Unknown fields on JSON DTO requests are rejected; empty-body routes do not consume caller data as authority. No `/api/chat`, streaming, raw document/vector downloads, caller-supplied history, or user/role impersonation headers.

## Session / CSRF

1. `GET /api/auth/me` always returns 200 with `{ "user": null }` or your own session status.
2. `GET /api/auth/csrf` returns `{ "requestToken": "..." }` and an HttpOnly antiforgery cookie. Keep both the browser-managed cookie and request token.
3. Include **`X-CSRF-TOKEN: <requestToken>` on every POST/PUT/PATCH/DELETE**. This includes login/register/logout, confirmation, multipart, conversations, and grants. No form-field or old custom-header substitute.
4. Login sets an HttpOnly session cookie. Refresh CSRF after login/logout because the token is principal-bound. Do not automatically replay arbitrary failed mutations.

Cookie/session and protected JSON responses include no-store. APIs return 401/403 JSON, not HTML redirects. Unknown `/api/*` is JSON 404, never the SPA. Never log credentials, confirmation queries, CSRF tokens, transcripts, source text, or provider credentials/bodies.

Pending status example (IDs/emails below are illustrative, not seeded accounts):

```json
{
  "user": {
    "id": "00000000-0000-0000-0000-000000000001",
    "email": "person@example.com",
    "emailConfirmed": false,
    "role": "Admin",
    "access": "verificationRequired"
  }
}
```

`role` is the current grant (`Regular`, `Admin`, or null), even before confirmation. `access` is `verificationRequired`, then `approvalRequired`, or `active`; verification takes precedence. Role alone does not grant active access.

## Errors

Every error body:

```json
{
  "error": "Check the supplied values.",
  "code": "validation_failed",
  "fieldErrors": { "email": ["Enter a valid email address."] }
}
```

`fieldErrors` is optional. Text is safe for encoded plain-text display, not raw HTML.

| HTTP | Codes / meaning |
| --- | --- |
| 400 | `validation_failed`, `csrf_invalid`, `invalid_confirmation`, `invalid_document`, `unsupported_document` |
| 401 | `unauthenticated`, `invalid_credentials` (includes unknown account/lockout) |
| 403 | `email_unverified`, `not_whitelisted`, `admin_required` |
| 404 | `not_found` (missing **or non-owned** conversation IDs) |
| 409 | `admin_safety`, `embedding_model_mismatch`, `conversation_changed`, `conversation_busy`, `request_id_conflict` |
| 429 | `rate_limited`, always with `Retry-After`; see [Simple2 rate-limit settings](../README.md#rate-limits) |
| 502 | `provider_error`, `provider_invalid_response` (no raw provider details) |
| 503 | `email_unavailable`, `provider_not_configured`; UI-only `client_not_built` until Client exists |
| 504 | `provider_timeout` |
| 500 | `internal_error`, safe generic failure; no SQL/exception details |

On 401 clear private client state and rediscover session. On access-related 403 refresh `me` and clear revoked/demoted protected state. Neither UI navigation guards nor cached cookie claims prove current access.

Pagination: `offset=0`, `limit=50` defaults; offset >=0 and limit 1–100, invalid bounds return 400. `Page<T> = { items, total, offset, limit }`. IDs provide deterministic tie-breaks. Lists never return unbounded rows.

## Public / session endpoints

All auth mutations require CSRF. Public auth is limited by IP; registration/resend additionally share a normalized-email throttle, and login has normalized-email throttling plus Identity lockout.

| Method / path | Request | Response |
| --- | --- | --- |
| GET `/api/auth/csrf` | None | 200 `{ requestToken }` + antiforgery cookie |
| GET `/api/auth/me` | None | 200 `SessionDto` (anonymous allowed) |
| POST `/api/auth/register` | `{ email, password }` | 202 `{ message }`, generic confirmation instructions; does not sign in |
| POST `/api/auth/resend-verification` | `{ email }` | Same generic 202 instructions |
| POST `/api/auth/confirm-email` | `{ userId, code }` | 204; invalid/expired link is 400 `invalid_confirmation` |
| POST `/api/auth/login` | `{ email, password }` | 200 `SessionDto` + session cookie, including limited accounts |
| POST `/api/auth/logout` | Empty | 204; 401 if no session |

Registration never accepts a role, creates a grant, auto-confirms, resets an existing password, or signs in. Duplicate registration has the same 202 body. Password policy: 12–256 characters including uppercase, lowercase, digit, and symbol. SMTP errors are safe/retryable; newly created accounts remain and resend recovers.

Email links land at `/verify-email?userId=...&code=...`. GET only loads the UI; POST confirms. Valid already-confirmed links are idempotent while valid. Confirmation neither switches the current identity nor establishes a session. Capture/remove query parameters in the frontend and do not double-decode the URL-safe token.

## Admin access grants

Whole group requires **current active Admin**. Admin includes Regular chat access, never ownership bypass.

| Method / path | Request | Response |
| --- | --- | --- |
| GET `/api/admin/access?offset=0&limit=50` | None | `Page<AccessGrantDto>`, normalized-email order |
| PUT `/api/admin/access` | `{ email, role: "Regular"\|"Admin" }` | 200 normalized-email upsert |
| DELETE `/api/admin/access/{id}` | None | 204 or 404 |

```json
{
  "id": "00000000-0000-0000-0000-000000000002",
  "email": "future@example.com",
  "role": "Regular",
  "registered": false,
  "emailConfirmed": false
}
```

No user IDs/history are exposed. Grants may exist before accounts; PUT does not create users or send passwords. Admin grants include chat; Regular demotes to chat only; DELETE removes both. Existing sessions reflect the change on their next request. Self-removal/demotion and changes that remove the last confirmed-account Admin return `409/admin_safety` transactionally. Removed access does not delete history.

The two server `.env` whitelist variables are initial seeds only. Removing/demoting a seeded email survives restart and changes to the lists.

## Admin documents

Whole group requires **current active Admin**; Regular cannot list even document metadata. No raw/vector download route.

| Method / path | Request | Response |
| --- | --- | --- |
| GET `/api/admin/documents?offset=0&limit=50` | None | `Page<DocumentDto>`, newest first |
| GET `/api/admin/documents/{id}` | None | 200 `DocumentDto` or 404 |
| POST `/api/admin/documents` | `{ name, content }` | 201 `DocumentDto`, Location header |
| GET `/api/admin/documents/upload-options` | None | 200 `{ "maximumFiles": 100 }` (or `null` for the value if unlimited); frontend selection limit only |
| POST `/api/admin/documents/file` | Multipart `file`, optional `name` | 201 `DocumentDto`, Location header |
| DELETE `/api/admin/documents/{id}` | None | 204 or 404 |

```json
{
  "id": "00000000-0000-0000-0000-000000000003",
  "name": "Example notes.txt",
  "addedAt": "2026-01-01T00:00:00+00:00",
  "characters": 1200,
  "chunks": 1
}
```

Limits come from Contracts: name 1–120 characters, nonempty extracted/pasted text <=250,000 characters, file <=10,000,000 bytes. TXT/MD/DOC/DOCX/text-PDF only; no OCR. One file per request; sequential multi-file UX is the client's responsibility. Authorization and CSRF occur before multipart parsing/extraction/paid calls. A complete document + all chunks commits atomically after embedding and a fresh authorization/model-dimension check; failures never partially index. Uploads are rate-limited per user.

**Deletion removes this document from future answers. Existing saved answers may still contain its excerpts.** Warn before deletion. A model/dimension mismatch requires deleting/reindexing the incompatible corpus, not a browser configuration/key editor.

## Private conversations

Whole group requires **current authenticated existing user + confirmed email + a current grant**. Unverified users get `email_unverified` before any missing-approval error. Admin cannot access another owner's list, messages, send, or delete.

| Method / path | Request | Response |
| --- | --- | --- |
| GET `/api/conversations?offset=0&limit=50` | None | `Page<ConversationDto>`, updated descending + ID tie-break |
| POST `/api/conversations` | Empty | 201 `ConversationDto`, title `New chat`, version 0 + Location |
| DELETE `/api/conversations/{id}` | None | 204, cascades only owner's messages; 404 if non-owned/missing; 409 if busy |
| GET `/api/conversations/{id}/messages?beforeSequence=...&limit=50` | Omit cursor for newest page | `MessagePageDto` |
| POST `/api/conversations/{id}/messages` | `{ message, clientRequestId, expectedVersion }` | 200 committed `ChatExchangeDto` |

```json
{
  "id": "00000000-0000-0000-0000-000000000004",
  "title": "New chat",
  "createdAt": "2026-01-01T00:00:00+00:00",
  "updatedAt": "2026-01-01T00:00:00+00:00",
  "version": 0
}
```

Message pages contain owner-scoped metadata and messages from one consistent DB snapshot:

```json
{
  "conversation": {
    "id": "00000000-0000-0000-0000-000000000004",
    "title": "New chat",
    "createdAt": "2026-01-01T00:00:00+00:00",
    "updatedAt": "2026-01-01T00:00:00+00:00",
    "version": 0
  },
  "items": [],
  "hasMore": false,
  "nextBeforeSequence": null
}
```

A direct link works even when the conversation is outside the first list page. `beforeSequence` is an optional positive **exclusive** upper bound. Items are ascending by sequence; use `nextBeforeSequence` only when `hasMore`. Do not regress the current version when an older-page response arrives.

Saved exchange shape:

```text
ChatExchangeDto = { conversationId, version, userMessage, assistantMessage }
MessageDto = { id, sequence, clientRequestId, role: "user"|"assistant",
               content, createdAt, sources: SourceDto[] }
SourceDto = { number, documentId, documentName, excerpt }
```

User sources are always empty. Assistant sources are private snapshots independent of live document rows. Sequences start at one, strictly increase, and append as a user/assistant pair; version increases once per pair. Title becomes the first successful question truncated to 80 characters. There is no rename endpoint.

### Send / retry protocol

- Message: nonblank 1–4,000 characters; the server trims surrounding whitespace. `clientRequestId` must be a fresh nonempty GUID for a logical question. Start with the page's `expectedVersion`.
- Under a nonblocking per-conversation lock, the server checks ownership/access, then existing request ID, then version.
- A committed ID + same trimmed question returns the **original saved exchange/version**, even when the supplied expectedVersion is old. Do not duplicate messages or assume replay's old version is the current conversation version.
- Same ID + different question: `409/request_id_conflict`. New ID + stale version: `409/conversation_changed`. Running send/delete: `409/conversation_busy`. Reload/reconcile before an intentional new send.
- On ambiguous network loss, preserve that ID and question and retry **the same logical send**. Do not generate another GUID and double-charge/save. A lost post-commit response is recoverable.
- Providers run outside SQLite transactions. Before commit the server rechecks current user/grant/ownership/version and cancellation, then saves both halves/version/title together. Success is returned only after durable commit. Cancellation/failure before commit leaves neither message. Once commit begins it finishes even if the response connection drops.
- Empty corpus is a saved answer pair with empty sources and no provider call. Provider/validation failures are not fabricated assistant messages. Preserve the user's draft on failure.

The server, not the caller, loads history (at most 12 saved messages, each clipped to 8,000 characters), retrieves passages, and assigns roles/sources/sequences. Questions/context/source excerpts leave the server for OpenRouter; see the README privacy/cost notice.
