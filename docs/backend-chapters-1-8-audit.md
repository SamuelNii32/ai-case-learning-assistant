Exit code: 0
Wall time: 1.6 seconds
Total output lines: 332
Output:
# CasePilot Backend Engineering Chapters 1–8 Audit

**Audit date:** 2026-12-02  
**Audit target:** checked-out working tree in `C:\Users\owner\IngestionApi`  
**Repository:** `SamuelNii32/ai-case-learning-assistant`  
**Branch / HEAD:** `feature/dotnet10-staging-bootstrap` / `0f5d28a221454aaa98a53ec06519892d4234e3f6` (`Upgrade CasePilot staging path to .NET 10`)

> **Synchronization note (2026-12-04):** This report intentionally records the
> working tree that was audited on 2026-12-02. The then-uncommitted upload
> pagination and upload-idempotency work has since been split into independent
> local review branches; this report does not claim those changes are already
> on `main`. The evidence and priorities remain useful as the baseline for
> reviewing those branches.

## Scope, method, and limitations

This is a static, repository-wide audit of the checked-out working tree. It traces representative browser-to-database/blob/AI/worker flows and reviews the backend, React integration, schema/bootstrap code, infrastructure, deployment configuration, and automated tests. It does not change application code, execute migrations, call paid AI services, access cloud accounts, or inspect production data.

The working tree is not clean. The audit includes the local files as they exist, but the following changes are **not part of HEAD**:

- Modified: `DatabaseMigrator.cs`, `Endpoints/UploadEndpoints.cs`, `Extensions/ServiceCollectionExtensions.cs`, `Infrastructure/Pagination.cs`, `Infrastructure/UploadRepository.cs`, `IngestionApi.Tests/AuthorizationBaselineTests.cs`, `IngestionApi.Tests/UploadWorkflowTests.cs`, `IngestionApi.csproj`, `Program.cs`, and `Services/UploadProcessingService.cs`.
- Untracked: `Infrastructure/IdempotencyRecoveryVerifier.cs`, `Infrastructure/IdempotencyRepository.cs`, `IngestionApi.Tests/IdempotencyRecoveryVerifierTests.cs`, `IngestionApi.Tests/IdempotencyRepositoryTests.cs`, and `IngestionApi.Tests/UploadRepositoryTests.cs`.

Those local changes include database-side upload pagination and an in-progress upload-idempotency implementation. Findings about them should not be assumed to exist on `main` until committed and reviewed. Exact line numbers refer to this working tree and will move as files change.

Priority meanings: **P0** immediate exploitable compromise or destructive correctness failure; **P1** important security/data-integrity/reliability work; **P2** material hardening, maintainability, or performance work; **P3** low-risk improvement or learning opportunity. No P0 finding was confirmed by static review.

## Architecture and end-to-end request flows

1. **Combined web host.** Vite builds React into the ASP.NET Core publish artifact (`IngestionApi.csproj:63-77`). ASP.NET serves static files and known client routes (`Program.cs:143-151`, `Extensions/CombinedSpaHostingExtensions.cs:6-78`) while API and OIDC callback routes continue to endpoint routing.
2. **Authentication.** Legacy `/auth/login` verifies BCrypt and issues a one-hour HMAC JWT (`Endpoints/AuthEndpoints.cs:71-136`). Auth0 uses authorization code + PKCE, nonce/correlation cookies, an HttpOnly application cookie, and no browser tokens (`Extensions/Auth0BffExtensions.cs:83-163`). The bridge resolves `auth0|…` through `UserIdentities`, reloads the local user/role/disabled state, then constructs a request-scoped local principal (`Extensions/CasePilotAuthenticationBridgeMiddleware.cs:17-109`).
3. **Upload and indexing.** `POST /uploads` validates multipart input and an idempotency key (`Endpoints/UploadEndpoints.cs:26-30,154-314`), stages and parses the PDF, stores PDF/JSON artifacts, writes upload metadata, and enqueues a durable index job (`Services/UploadProcessingService.cs:173-292`). The worker claims jobs transactionally and creates OpenAI embeddings (`Infrastructure/IndexJobs.cs:131-220,361-468`).
4. **RAG/chat.** Search and ask endpoints verify document access, load persisted chunks, embed the question, rank by cosine similarity, call a chat model, stream when requested, and persist messages (`Program.cs:1110-1143,1189-2263`). OpenRouter can serve chat; embeddings always use OpenAI (`Extensions/ServiceCollectionExtensions.cs:26-52`, `Infrastructure/IndexJobs.cs:378-421`).
5. **Sessions and notes.** Session endpoints derive the user from the server principal and repositories scope reads/writes by `UserId` (`Program.cs:2394-2739`, `Infrastructure/SessionRepository.cs:96-449`).
6. **Classes and instructor supervision.** Endpoint role checks require the live local instructor claim; repository queries also bind `InstructorId` to class/session access (`Program.cs:789-797,2794-3332`, `Infrastructure/ClassRepository.cs:174-214,699-781,917-1088`). Students obtain document access only through ownership or class assignment (`Infrastructure/UploadRepository.cs:54-126`).
7. **React integration.** BFF mode uses same-origin cookies and automatically obtains `X-CSRF-TOKEN` for mutations; JWT mode retains its Bearer/localStorage rollback path (`src/lib/api.js:28-175`, `src/contexts/AuthContext.jsx:42-218`). PDF URLs, uploads, downloads, and streaming all use the shared API surface, although two direct admin fetches remain (`src/pages/admin/SessionDetail.jsx:23-32`, `src/pages/admin/Sessions.jsx:80-90`).

## Chapter coverage matrix

| Chapter/topic | Status | Priority | Primary evidence |
|---|---|---:|---|
| 1. HTTP methods and semantics | Partially implemented | P2 | `Program.cs:866-3325`; state-changing GET at `Program.cs:2933-2953` |
| 1. Status codes | Partially implemented | P2 | `Endpoints/UploadEndpoints.cs:154-314`; inconsistent ad-hoc errors throughout `Program.cs` |
| 1. Headers and lifecycle | Implemented | P2 | `Extensions/WebApplicationExtensions.cs:15-170`; `Endpoints/UploadEndpoints.cs:154-205` |
| 1. Routes/query/body/JSON | Implemented | P2 | `Program.cs:2368-2483,2794-3183` |
| 2. Routing | Implemented | P3 | `Program.cs`, `Endpoints/*.cs` |
| 2. DTOs | Partially implemented | P2 | `Program.cs:3450-3512`; manual JSON in `Endpoints/AuthEndpoints.cs:19-45` |
| 2. Validation | Partially implemented | P1 | `Services/UploadProcessingService.cs:175-231`; weak length validation on text DTOs |
| 2. Dependency injection/lifetimes | Partially implemented | P2 | `Extensions/ServiceCollectionExtensions.cs:54-76` |
| 2. Async I/O | Partially implemented | P2 | repositories are async; blocking calls at `Program.cs:1128,1362,2041` |
| 2. Endpoint/service responsibilities | Partially implemented | P2 | `Program.cs` is >3,500 lines; upload service is a positive exception |
| 3. PostgreSQL/SQLite/data access | Implemented | P2 | `Infrastructure/DatabaseOptions.cs:7-65`; raw ADO.NET repositories |
| 3. CRUD/connections | Implemented | P2 | `Infrastructure/*Repository.cs` |
| 3. Migrations | Partially implemented | P1 | startup DDL `Program.cs:154-707`; `DatabaseMigrator.cs:101-363` |
| 3. Async/query correctness | Partially implemented | P1 | parameterization is strong; SQL typo at `Infrastructure/SessionRepository.cs:296,329` |
| 4. Filtering/search | Implemented | P2 | `Infrastructure/SessionRepository.cs:96-244`; `Infrastructure/ClassRepository.cs:699-781` |
| 4. Deterministic sorting | Partially implemented | P2 | upload page tie-breaker; older lists lack one |
| 4. Pagination/metadata | Partially implemented | P1 | SQL paging for uploads/sessions; classes page in memory at `Program.cs:2834-2847` |
| 4. Efficient queries | Partially implemented | P2 | N+1 artifact reads in `Program.cs:2405-2448`; `/cases` scans storage |
| 5. Cookies | Implemented | P2 | `Extensions/Auth0BffExtensions.cs:54-138` |
| 5. Sessions/stateless state | Partially implemented | P1 | encrypted cookie plus live DB revalidation; no session registry |
| 5. Expiration | Implemented | P2 | 8-hour sliding cookie, 1-hour JWT |
| 5. Logout/invalidation | Partially implemented | P1 | logout exists; tickets/process and sessions are not centrally revocable |
| 6. Primary keys | Implemented | P3 | `Program.cs:209-488` |
| 6. Foreign keys/relationships | Partially implemented | P1 | only `UserIdentities.UserId` has a declared FK |
| 6. Unique constraints | Implemented | P2 | email, identity, membership, assignment, join-code constraints |
| 6. Normalization/integrity | Partially implemented | P1 | JSON fields and unconstrained relationship columns |
| 6. Data consistency/migrations | Partially implemented | P1 | some transactional deletes/claims; upload spans DB/blob/queue |
| 7. Authentication | Implemented | P1 | JWT and Auth0 BFF with explicit validation |
| 7. Authorization/roles/ownership | Implemented | P1 | live role reload and scoped repository queries |
| 7. Password/account lifecycle | Partially implemented | P1 | BCrypt present; verification/recovery absent |
| 7. OAuth/OIDC | Implemented | P1 | code+PKCE, state handler, nonce, correlation |
| 7. Mass assignment/exposure | Partially implemented | P2 | narrow DTOs, but ad-hoc/manual bodies and supervision data need review |
| 7. SQL injection | Implemented | P1 | parameters throughout; only fixed internal identifiers interpolated |
| 7. XSS/untrusted AI/PDF | Partially implemented | P1 | React escaping; no explicit sanitization/CSP; PDF parser attack surface |
| 7. CSRF | Implemented | P1 | BFF mutation and legacy state-changing-GET validation |
| 7. CORS | Partially implemented | P2 | credentialed Vercel preview wildcard |
| 7. HTTPS/TLS/proxies | Partially implemented | P1 | HSTS/HTTPS; proxy trust requires careful production config |
| 7. Rate limiting/abuse | Implemented | P2 | global/auth/upload/AI limiters; Redis optional |
| 7. Secrets | Partially implemented | P1 | fail-fast settings; tracked `.env*` operational risk |
| 7. Safe logging | Partially implemented | P1 | request metadata is safe; prompts in URLs and exception messages can leak |
| 7. Session/token invalidation | Partially implemented | P1 | disabled/role changes rechecked; no immediate cookie/JWT revocation |
| 7. Refresh-token security | Not applicable | P3 | `SaveTokens=false`; no refresh token is issued/stored |
| 8. Resource routes/nesting | Partially implemented | P2 | good class/session nesting mixed with action routes `/ask`, `/index` |
| 8. PUT vs PATCH | Implemented | P3 | partial rename/note edits correctly use PATCH |
| 8. Idempotency/duplicates | Partially implemented | P1 | local upload idempotency; other mutations vary |
| 8. Retry/cancellation/partial failure | Partially implemented | P1 | cancellation widespread; multi-resource upload/delete compensations are best effort |
| 8. Problem Details/validation errors | Partially implemented | P2 | global 500 Problem Details only |
| 8. Versioning/backward compatibility | Partially implemented | P2 | path rewrite alias, no versioned contract governance |
| 8. OpenAPI | Partially implemented | P2 | development Swagger, sparse endpoint metadata/security schemas |

## Detailed Chapter 1 — Web and HTTP foundations

| Topic | Status and evidence | What the code does | Risk and CasePilot scenario | Recommendation / priority | Verification |
|---|---|---|---|---|---|
| HTTP methods and semantics | **Partially implemented.** Minimal routes use GET/POST/PATCH/DELETE appropriately (`Program.cs:2368-3325`, `Endpoints/UploadEndpoints.cs:26-145`). `GET /classes/{id}/join-code` calls `GetOrCreateJoinCodeAsync` (`Program.cs:2933-2953`). AI `/ask` GETs persist messages (`Program.cs:1189-1245`). | Most reads and mutations have sensible methods, but two GET families can change state. | A prefetcher, crawler, retry, or cache can create a join code or duplicate a persisted question. Queries also put sensitive questions in URLs. | Move state-changing behavior to POST while retaining a documented compatibility route temporarily; make GET join-code read-only. **P1 for AI query privacy, P2 for join-code semantics.** | Add tests proving GETs do not mutate and POST retries do not duplicate messages/codes. |
| Status codes | **Partially implemented.** Upload uses 201/400/409/415 (`Endpoints/UploadEndpoints.cs:26-30,154-314`); async indexing uses 202 (`Program.cs:1007-1088`); protected resources commonly use non-disclosing 404. Errors otherwise use many anonymous `{ error }` shapes (`Program.cs:2490-3320`). | Codes generally convey outcomes, but creation sometimes returns 200 (`POST /classes`, notes) and malformed JSON can fall into global 500. | Clients cannot reliably distinguish validation, conflict, and server failure; retries may be unsafe. | Standardize successful creation and RFC 7807 validation responses without breaking existing clients abruptly. **P2.** | Contract tests per endpoint group for status and content type. |
| Headers and lifecycle | **Implemented with gaps.** Request IDs, no-store for auth, HSTS, HTTPS, forwarded-header handling, exception handling, CORS, auth, rate limiting, authorization are ordered in `Extensions/WebApplicationExtensions.cs:15-170`. Upload reads multipart with cancellation (`Endpoints/UploadEndpoints.cs:173-199`). | The middleware pipeline is deliberate and request cancellation propagates widely. | Missing browser hardening headers and incorrect trusted-proxy settings could weaken transport/origin assumptions. | Keep the ordering; add tested security headers and deployment-specific proxy tests. **P2.** | Integration tests for middleware order, cache headers, HTTPS scheme, forwarded headers, and aborted requests. |
| Routes, query parameters, bodies, JSON | **Implemented.** Typed route constraints and DTO bodies exist (`Program.cs:984,2368-2483,3450-3512`); filters/pagination use query values (`Program.cs:2398-2404,3158-3175`). | ASP.NET binding and `ReadFromJsonAsync` coexist with manual `JsonDocument` and `StreamReader` parsing. | Invalid JSON handling differs; an oversized note/class name can reach storage because lengths are not consistently bounded. | Retain minimal APIs, consolidate input parsing and apply explicit length/range validation. **P2.** | Malformed JSON, oversized strings, duplicate headers, missing fields, and cancellation tests. |

## Detailed Chapter 2 — API foundations

| Topic | Status and evidence | What the code does | Risk and CasePilot scenario | Recommendation / priority | Verification |
|---|---|---|---|---|---|
| Routing | **Implemented.** Route registration spans `Program.cs:866-3332` and `Endpoints/AuthEndpoints.cs`, `UploadEndpoints.cs`, `TutorEndpoints.cs`, `DebugEndpoints.cs`. | Minimal API routing supports typed IDs, nested resources, and a combined SPA fallback that excludes API/callback routes. | The large registration surface makes collision and policy omissions hard to review. | Keep minimal APIs; incrementally group endpoint modules and apply shared metadata, not a framework rewrite. **P3.** | Route inventory/snapshot test plus `CombinedSpaHostingTests.cs:18-55`. |
| DTOs | **Partially implemented.** Records/classes exist for class, note, session, tutor and upload data (`Program.cs:3450-3512`, `TutorContracts.cs`), while auth and session start manually parse JSON (`Endpoints/AuthEndpoints.cs:19-45`, `Program.cs:3209-3227`). | DTOs reduce over-posting on many endpoints, but conventions are inconsistent. | Manual parsing silently converts malformed JSON to “missing fields”; response contracts drift between arrays and paged envelopes. | Use explicit request/response DTOs for touched endpoints; do not create DTOs merely for trivial scalar responses. **P2.** | Serialization and malformed-body contract tests. |
| Validation | **Partially implemented.** Email/password checks (`Endpoints/AuthEndpoints.cs:42-58`), pagination caps (`Infrastructure/Pagination.cs:12-37`), PDF size/type/page parsing (`Services/UploadProcessingService.cs:175-231`), and due-date normalization (`Program.cs:3380-3432`) exist. | Important boundary values are validated, but class names, notes, prompts, objectives, filenames and reading questions lack consistent maximum lengths. | A user can store very large notes/prompts or create expensive AI/database work. Extension/MIME checks alone are not PDF validation, although parser validation follows. | Define business limits at endpoint boundaries and return validation Problem Details. **P1 for AI/persisted text limits; P2 otherwise.** | Boundary/fuzz tests for every public body/query field. |
| Dependency injection and lifetimes | **Partially implemented.** Services/repositories are registered mostly as singletons (`Extensions/ServiceCollectionExtensions.cs:54-76`), with per-operation connections. | Stateless repositories are safe as singletons; `ChatClient`, settings and storage clients are appropriately reused. | Stateful singleton stores/caches and in-process logout tickets do not coordinate across instances; future mutable repository state would be unsafe. | Document singleton thread-safety; replace only process-local security state that must be distributed. **P2.** | Concurrency tests and two-instance logout/session tests. |
| Async/await and asynchronous I/O | **Partially implemented.** Repositories use `OpenAsync`, `ExecuteReaderAsync`, cancellation; worker embedding batches are async (`Infrastructure/IndexJobs.cs:383-421`). Search/ask call synchronous `GenerateEmbedding` and streaming clients without cancellation overloads (`Program.cs:1128,1362,1990,2041,2212`). Startup DDL blocks synchronously (`Program.cs:154-707`). | Most database/blob paths are nonblocking, but expensive AI/PDF/startup work can occupy request threads. | On Free F1, concurrent RAG requests can exhaust threads and make health checks time out. | Use async SDK APIs with cancellation and move CPU-heavy parsing off latency-sensitive request paths where justified. **P2.** | Load test concurrent search/stream cancellation and cold startup. |
| Endpoint/service responsibilities | **Partially implemented.** `UploadProcessingService` owns upload orchestration (`Services/UploadProcessingService.cs:154-340`), but `Program.cs` contains SQL, AI prompts, storage, mapping and HTTP logic across >3,500 lines. | Some good service boundaries exist, but several endpoints own too many concerns. | Changes to chat authorization or response format can accidentally break persistence and streaming. | Extract cohesive behavior only when modifying it (for example, RAG orchestration); avoid a broad architecture rewrite. **P2.** | Characterization tests before extraction. |

## Detailed Chapter 3 — Relational data access

| Topic | Status and evidence | What the code does | Risk and CasePilot scenario | Recommendation / priority | Verification |
|---|---|---|---|---|---|
| Actual data-access method | **Implemented.** `DatabaseOptions` selects SQLite or PostgreSQL (`Infrastructure/DatabaseOptions.cs:7-65`). Repositories use provider-neutral raw ADO.NET. Dapper is referenced in `IngestionApi.csproj:30` but no production code uses it. | Each operation opens/disposes a connection and uses `DbCommand`. | The `Sqlite*Repository` names obscure PostgreSQL support; an unused Dapper package adds supply-chain surface/confusion. | Rename only opportunistically; remove unused dependency after confirming no reflection/tool dependency. **P3.** | CI already verifies PostgreSQL (`.github/workflows/ci.yml:86-170`); retain SQLite tests. |
| CRUD and connections | **Implemented.** User/upload/session/class/tutor/message repositories cover CRUD and dispose connections/readers (`Infrastructure/*Repository.cs`). | Ownership conditions are commonly embedded in SQL, which is a strong object-authorization pattern. | Multi-step operations may observe changes between separate queries where no transaction exists. | Keep DB details in repositories; add transactions only where atomicity is required. **P2.** | Real-repository tests for create/update/delete and concurrent ownership changes. |
| Migrations | **Partially implemented.** Runtime executes `CREATE TABLE IF NOT EXISTS` and repeated `ALTER TABLE` (`Program.cs:154-707`); `DatabaseMigrator` creates/imports PostgreSQL (`DatabaseMigrator.cs:101-363`). | Schema bootstrap is additive and imports SQLite data, but there is no ordered/versioned migration history or rollback record. | A partial deployment can leave different instances on different schemas; failed DDL may be difficult to diagnose or reverse. | Introduce a small versioned migration ledger compatible with current ADO.NET when a schema change is next approved; do not adopt EF solely for mig…5372 tokens truncated…ogram.cs:2581-2605,2627-2661`). No full-replacement PUT need was identified. | Partial changes have correct semantics. | PATCH bodies lack formal validation/content-type documentation. | Keep PATCH; add DTO/schema validation. **P3.** | Patch only intended field and ownership tests. |
| Idempotency and duplicate-request protection | **Partially implemented.** Local changes require an upload `Idempotency-Key`, fingerprint content, store outcomes and detect conflicts (`Endpoints/UploadEndpoints.cs:154-314`, `Infrastructure/IdempotencyRepository.cs`). Class membership/assignment use composite keys/upsert-like behavior. Session/note/class creation lacks keys. | High-cost uploads are being protected; deletes are mostly idempotent. | A network retry can create duplicate sessions/classes/notes; an interrupted upload may remain “processing” without recovery. | Finish/review upload recovery first; add idempotency only to costly or externally retried creates, not every mutation. **P1.** | Concurrency, same-key/same-body, key conflict, crash/restart, replay and retention tests. |
| Retry, cancellation and partial failures | **Partially implemented.** `RequestAborted` is propagated broadly; SSE checks disconnects; durable jobs have claims/heartbeats/stale recovery (`Infrastructure/IndexJobs.cs:131-301,481-553`). Blob/DB/queue cleanup is compensating (`Services/UploadProcessingService.cs:292-333`). | Long work is cancellable in many paths and indexing survives process restarts. | Some synchronous SDK calls ignore cancellation; best-effort artifact deletion can leave storage leaks; automatic client retry policy is minimal. | Define retryable status/errors, use bounded provider retries with jitter, and run a reconciliation job/report for orphaned resources. **P1.** | Fault injection for DB/blob/OpenAI/timeouts and client disconnect tests. |
| Problem Details and validation errors | **Partially implemented.** Global unhandled errors return `application/problem+json` (`Extensions/WebApplicationExtensions.cs:71-91`); most expected failures return unrelated `{error}` objects. | Production exception details are suppressed. | Frontend must special-case errors; traces cannot consistently correlate field errors. | Introduce a common Problem Details helper for new/touched endpoints with stable error codes and request ID. Preserve old shapes during transition if needed. **P2.** | Schema/content-type tests for 400/401/403/404/409/429/500. |
| API versioning/backward compatibility | **Partially implemented.** Middleware rewrites `/api/v1` and `/api/v1/...` to existing routes and sets `X-API-Version` (`Extensions/WebApplicationExtensions.cs:53-67`). Legacy JWT and duplicate routes remain for rollback. | This is an alias, not isolated version routing or a compatibility policy. | A breaking change to an unversioned handler silently changes “v1” too. | Publish a compatibility/deprecation policy; introduce real versioned groups only when the first breaking change is needed. **P2.** | Contract snapshots for unversioned and v1 aliases. |
| OpenAPI | **Partially implemented.** Swagger is registered (`Extensions/ServiceCollectionExtensions.cs:126-136`) and served only in Development (`Program.cs:146-150`); most endpoints lack `.Produces`, request schemas, security definitions and descriptions. | A basic document exists but is not a reliable client/security contract. | Consumers and reviewers cannot see required auth, CSRF, error shapes, streaming, range or idempotency semantics. | Complete metadata for public/protected endpoint groups and generate a CI OpenAPI artifact; keep interactive UI non-production. **P2.** | OpenAPI snapshot/lint and security-scheme assertions. |

## Security findings

### Confirmed vulnerabilities or missing controls

1. **P1 — Sensitive AI prompts are accepted in query strings.** `/ask/{uploadId}?q=...` and the development SSE prompt can be retained in browser, IIS/App Service, proxy and telemetry URLs (`Program.cs:866-909,1189`). This is a confidentiality exposure, not merely style.
2. **P1 — No server-side session/token revocation.** Live local status prevents disabled/deleted/role-stale access, but an otherwise valid stolen cookie/JWT cannot be individually revoked (`Extensions/CasePilotAuthenticationBridgeMiddleware.cs:17-109`).
3. **P1 — Relational integrity is largely application-only.** Missing FKs permit orphaned private data and relationships (`Program.cs:209-488`). This is a security-relevant retention/authorization integrity issue.
4. **P1 — Hostile PDF processing is not isolated.** Files are size/page/parser validated, but parsing/layout/image extraction occurs in the web process (`Services/UploadProcessingService.cs:83-145,173-231`). A crafted file can consume CPU/memory or exercise parser vulnerabilities.
5. **P2 — Browser hardening headers/CSP are absent.** HSTS exists, but no evidence of CSP, `nosniff`, frame restrictions or permissions policy was found in `WebApplicationExtensions` or static host configuration.
6. **P1 — Operational environment files are tracked.** No secret values were displayed or verified, but tracking `.env*`/development configuration creates a high-probability future disclosure path.

### Suspected risks requiring runtime or deployment verification

- Whether any tracked environment file or Git history actually contains a secret. Run an approved history scanner; do not paste results containing values into tickets/chat.
- Whether Azure App Service forwarded headers, HTTPS scheme, cookie domain/path, Data Protection persistence, and direct-origin access match the documented production design.
- Whether the credentialed Vercel-preview CORS rule is still required and who can create matching preview hosts.
- Whether PDF libraries remain patched against current advisories and how pathological PDFs behave under F1 resource limits.
- Whether multi-instance logout tickets, rate limiting and Data Protection behave correctly; unit tests cannot establish Azure topology behavior.
- Whether Auth0 tenant settings, allowed callback/logout URLs, connection type, development keys and session lifetime match code.

### Controls with strong evidence

- Auth0 code flow uses PKCE, nonce, correlation, secure cookies, safe local redirects and `SaveTokens=false`.
- BFF CSRF checks validate antiforgery plus Origin/Referer before mutation logic.
- Local identity, role and disabled status are reloaded from trusted storage per protected request.
- SQL parameters are used for runtime user input; object access is usually constrained in SQL.
- Non-owner/private-resource requests commonly return 404, reducing object enumeration.
- JWT issuer, audience, signature and lifetime are validated; production secrets/settings fail fast.

## Engineering quality findings

1. **Confirmed runtime SQL defect (P1):** `ORDER BY CreatedAt) ASC` in message and note reads (`Infrastructure/SessionRepository.cs:296,329`). Existing tests do not execute those real repository paths.
2. **Schema evolution risk (P1):** startup DDL and broad duplicate-column catches replace versioned migrations (`Program.cs:154-707`).
3. **Cross-resource consistency (P1):** uploads span filesystem/blob, metadata, idempotency and job queue. Compensation is thoughtful but crash recovery is unfinished/uncommitted.
4. **Unbounded/in-memory collection work (P1/P2):** `/classes/mine` pages after full load; `/cases` scans all summaries; `/sessions/mine` performs artifact lookups per row.
5. **Main-file complexity (P2):** `Program.cs` combines startup schema, routing, SQL, AI orchestration, response mapping and helper types, increasing regression risk.
6. **Provider naming/dependency drift (P3):** `Sqlite*Repository` classes support PostgreSQL, while Dapper is referenced but unused.
7. **Inconsistent API errors (P2):** global errors are Problem Details; expected errors are many incompatible anonymous shapes.
8. **Incomplete cancellation (P2):** synchronous embedding/stream calls remain in request handlers.
9. **Test realism gaps (P1):** strong auth tests exist, but session message/note SQL, end-to-end AI/tutor, PDF adversarial inputs, cross-provider paging, and reverse-proxy behavior are under-tested.
10. **Deployment positives:** combined artifact verification excludes development configuration (`IngestionApi.csproj:25-27`, `scripts/verify-appservice-publish.js:15-35`), CI tests Windows/Linux publish, PostgreSQL, Redis and Azurite (`.github/workflows/ci.yml`).
11. **Frontend test discovery is not bounded (P2):** Vitest's configuration excludes `node_modules` but not generated `artifacts/**` worktrees (`vite.config.js:45-61`). A normal `npm run test:run` collected stale copies and failed tests outside the canonical source tree, making local/CI outcomes depend on leftover artifacts.

## Existing automated-test assessment

The repository has substantial targeted coverage: baseline JWT authentication/authorization, Auth0 OIDC and cookie security, mapping/provisioning, BFF role reload and CSRF, disabled/unlinked users, SPA routing, upload validation/idempotency work, PostgreSQL verification, and frontend auth/API mode tests (`IngestionApi.Tests/*.cs`, `src/**/*.test.{js,jsx}`).

Fresh audit runs produced these results:

- `dotnet test IngestionApi.Tests\IngestionApi.Tests.csproj --no-restore --no-build`: **183 passed, 0 failed, 0 skipped**.
- `npm run test:run`: **failed because Vitest collected generated/stale tests under `artifacts/worktrees`**. The first run reported 48 files passed and 3 artifact-copy files failed (138 tests passed, 3 failed); a filtered attempt still matched paths containing `src` under the artifact worktrees and reported 49 files passed and 2 artifact-copy files failed (139 passed, 2 failed). The displayed failures were not in canonical `src`, but the suite is still correctly reported as failed because discovery is not isolated.
- The initial parallel lint invocation did not return before its execution cell timed out, so no fresh lint result is claimed.

No paid/network AI requests were made.

## Practical exercises using CasePilot

| # | Files | Learning objective | Task | Success criteria |
|---:|---|---|---|---|
| 1 | `Infrastructure/SessionRepository.cs`, new repository tests | Debug SQL and test the real data layer | Reproduce the `CreatedAt)` failure with SQLite, correct it, and verify stable order. | Both message and note reads pass with 0/1/many rows and tied timestamps. |
| 2 | `Program.cs:2821-2847`, `Infrastructure/ClassRepository.cs` | Database pagination and query design | Design SQL paging/count for instructor classes without changing response shape. | Page cap, count, stable order, page 1/2 and instructor isolation tests pass. |
| 3 | `Program.cs:1189-2263`, `src/pages/Workspace.jsx` | HTTP semantics/privacy tradeoffs | Propose a POST-based AI stream initiation compatible with cancellation/SSE. | No prompt in URL/logs; ownership, CSRF, cancellation and legacy transition are tested. |
| 4 | `Program.cs:209-488`, `DatabaseMigrator.cs` | Relational modelling | Produce an orphan-report query and FK migration design for Sessions/Messages/Notes. | Dry run reports counts only; migration defines deliberate delete behavior and rollback. |
| 5 | `Extensions/CasePilotAuthenticationBridgeMiddleware.cs`, auth tests | Authorization reasoning | Build a table of bearer/cookie/unlinked/disabled/role-changed outcomes for read/write routes. | Negative tests prove client headers/body cannot supply user ID/role and mutations require CSRF only for cookies. |
| 6 | `Extensions/Auth0BffExtensions.cs`, Data Protection config | Stateful security | Design a session security-stamp/logout-all mechanism. | Stolen old cookie fails after revocation; role changes still apply live; no Auth0 token reaches JS. |
| 7 | `Services/UploadProcessingService.cs`, upload tests | Partial failure engineering | Inject failures after PDF, summary, metadata and queue writes. | No private orphan becomes accessible; recovery reports/repairs every state idempotently. |
| 8 | `Endpoints/UploadEndpoints.cs`, PDF analyzer | Untrusted file handling | Assemble safe malformed/truncated/oversized PDF tests without real malware. | Requests reject predictably within time/memory bounds and disclose no parser internals. |
| 9 | `Extensions/WebApplicationExtensions.cs`, integration tests | HTTP response security | Specify CSP, nosniff, frame and permissions headers for React/PDF/Auth0. | SPA, PDF range, OIDC callback and SSE still work; header tests pass. |
| 10 | `src/lib/api.js`, `Program.cs` routes | API contract comprehension | Generate a frontend-caller-to-backend-route inventory including method/auth/CSRF/response. | Every exported API function maps to one route; direct fetches and unsupported routes are identified. |
| 11 | `Infrastructure/IndexJobs.cs` | Concurrency and queues | Test two workers racing to claim one job plus stale-lease recovery. | Exactly one active lease; stale job is reclaimed; wrong worker cannot complete it. |
| 12 | `Infrastructure/Pagination.cs`, upload/session/class repositories | Cross-provider querying | Run identical paging/filter/tie tests on SQLite and PostgreSQL. | Same item order/count/isolation; EXPLAIN identifies useful indexes. |
| 13 | `Endpoints/AuthEndpoints.cs` | Secure account lifecycle | Threat-model legacy signup/instructor invites/recovery without implementing Auth0 email auto-linking. | Design includes verified ownership, expiry/replay controls, rate limits and audit events. |
| 14 | `Extensions/WebApplicationExtensions.cs`, error-producing endpoints | Consistent errors | Introduce a small Problem Details helper in a sandbox branch for one endpoint group. | Stable code/field errors and request ID; frontend test handles old and new shapes during transition. |
| 15 | `.github/workflows/ci.yml`, publish scripts | Deployment verification | Add a local reverse-proxy smoke design for headers, cookies, range and SSE. | Test distinguishes direct App Service from trusted-proxy mode and detects unsafe forwarding. |

**Best exercise to attempt first:** Exercise 1. It is small, directly tied to a confirmed production-path defect, teaches repository integration testing and deterministic ordering, and has a crisp success boundary without architectural changes.

## Prioritized implementation roadmap

### Batch 1 — Correctness characterization (small, independent)

1. Add real-repository tests for session message and note reads.
2. Fix the two `ORDER BY CreatedAt)` SQL defects.
3. Add malformed-body and maximum-length tests for session notes/class names/AI prompts, then enforce agreed limits.

**Dependencies/tradeoffs:** none beyond an isolated test database. **Regression risk:** low; query changes affect session/history UI. This is the proposed first implementation batch.

### Batch 2 — Relational integrity and migrations

1. Add a read-only orphan/inconsistency report for every relationship.
2. Introduce a minimal ordered schema-version ledger.
3. Add FKs in small groups, beginning Messages→Sessions, Notes→Users/Sessions/Uploads, memberships/assignments→parents; choose delete rules explicitly.
4. Add normalized-email collision reporting before any case-insensitive unique constraint.

**Dependencies/tradeoffs:** requires clean orphan reports and database backups. **Regression risk:** medium/high because previously tolerated inconsistent rows will fail writes/migrations.

### Batch 3 — AI privacy and cancellation

1. Stop placing questions/prompts in URLs; design POST initiation or one-time stream handles.
2. Redact query strings/document text from logs.
3. Use async, cancellable embedding/chat calls.
4. Add bounded prompt lengths, concurrency limits and provider failure mapping.

**Dependencies/tradeoffs:** frontend/backend contract transition and SSE design. **Regression risk:** medium for streaming and browser cancellation.

### Batch 4 — Upload/idempotency reliability

1. Separate and review the current uncommitted pagination and idempotency work.
2. Finish crash-safe stale-claim recovery/reconciliation with retention.
3. Fault-inject blob/DB/queue transitions.
4. Add the composite upload paging index only after PostgreSQL `EXPLAIN` confirms benefit.

**Dependencies/tradeoffs:** schema migration and operational recovery ownership. **Regression risk:** high around duplicate uploads and cleanup; deploy behind observation/metrics.

### Batch 5 — Session and browser hardening

1. Add server-side session version/revocation and multi-instance-safe logout tickets.
2. Add CSP, nosniff, frame and permissions headers compatible with Auth0, PDF.js and SSE.
3. Narrow CORS by environment and verify forwarded-header assumptions.
4. Untrack operational env files after history scan; enable secret scanning.

**Dependencies/tradeoffs:** shared storage/DB for revocation, Auth0/Azure browser testing. **Regression risk:** medium/high for login/logout and PDF worker CSP.

### Batch 6 — API consistency and measured performance

1. Move `/classes/mine` paging/count into SQL; batch session artifact metadata and replace global summary scanning.
2. Adopt Problem Details for newly touched groups and enrich OpenAPI.
3. Establish a deprecation/versioning policy and remove duplicate routes only after frontend telemetry confirms no callers.
4. Remove unused dependencies and rename misleading repository types opportunistically.

**Dependencies/tradeoffs:** contract compatibility and performance baselines. **Regression risk:** medium for clients relying on legacy array/error shapes.

## Five most important findings

1. Relational integrity is incomplete: almost every application relationship lacks a database foreign key, allowing orphaned private data and authorization inconsistencies.
2. Session message and note reads contain a confirmed SQL syntax error that current tests miss.
3. AI prompts/questions travel in query strings, creating a concrete privacy leak through browser/server/proxy logs and history.
4. Auth0 BFF protocol and object authorization are comparatively strong, but immediate server-side session/JWT revocation and multi-instance logout handling remain unfinished.
5. Upload/indexing reliability is thoughtfully designed but spans blob, DB, idempotency and queue state; the recovery/idempotency work is still uncommitted and needs crash-injection review before reliance.

## Proposed first implementation batch

Add real SQLite repository/endpoint tests that reproduce both session SQL failures, fix only those two queries, and add deterministic-order assertions. In the same reviewable batch, agree on and test safe length limits for notes, class names and AI prompts; enforcement can be a separate commit if API-contract impact needs review.

## Areas requiring additional runtime testing

- Frontend test discovery must exclude generated artifact/worktree directories, then the canonical frontend suite and lint must be re-run. Backend tests currently pass 183/183.
- Real PostgreSQL query plans, migration-from-existing-schema and FK orphan reports.
- Azure App Service HTTPS/forwarded headers, cookies, Data Protection persistence, restarts and scale-out.
- Real Auth0 callback, session expiry, logout, replay, disabled user and account-linking behavior with disposable accounts.
- PDF range/download behavior and adversarial PDF CPU/memory limits on the actual App Service plan.
- OpenAI/OpenRouter timeouts, streaming cancellation, model compatibility and rate/error mapping using non-production quotas.
- Multi-instance job claims, Redis rate limiting, logout tickets and session revocation.
- End-to-end instructor/student workflows, especially tutor progress, session messages/notes, class assignment and cross-user denial.

---

This report intentionally recommends incremental fixes around the existing architecture. It does not recommend repositories, middleware, controllers, an ORM, or a new service boundary merely because those patterns appear in a curriculum.
