# 12 — Decision log (ADRs)

Short Architecture Decision Records. Status is **Proposed** until you approve the plan; after that, changes get a new ADR that supersedes the old one.

---

## ADR-001: .NET 10 modular monolith

- **Status:** Proposed
- **Context:** One developer and one household of users. You trust .NET above anything else for the backend.
- **Decision:** A single ASP.NET Core 10 (LTS) service with Domain / Application / Infrastructure / Api projects, enforced by architecture tests.
- **Alternatives:**
  - Microservices: operational cost with no benefit at this scale.
  - Azure Functions: cold starts, awkward for OIDC + SSE + long-running background jobs.
  - .NET 11 (STS): shorter support window. Upgrade to .NET 12 LTS in late 2027.
- **Consequences:** Simple to run and debug. If the AI worker ever needs to scale independently, it can be split into its own Container App because it only talks to the job table and the ports.

## ADR-002: PostgreSQL over SQL Server

- **Status:** Proposed
- **Context:** We need fuzzy title matching, JSON payload storage and low cost.
- **Decision:** PostgreSQL 17 (in Docker on your PC, per ADR-018) with `pg_trgm` and `jsonb`, through EF Core + Npgsql.
- **Alternatives:**
  - Azure SQL Database serverless free offer: free, but auto-pause means cold resumes of up to a minute, and its fuzzy matching is weaker.
  - Cosmos DB: wrong shape for relational ownership data.
- **Consequences:** Excellent fuzzy search; Entra/managed-identity auth supported; portable to any host. About $16/month for the smallest always-on tier.

## ADR-003: Expo (React Native) for iOS and web

- **Status:** **Accepted** (D1, 2026-10-12: keep Expo "only if it lets me do iOS without a Mac and without paying Apple"). It does: GitHub's free macOS runners build it and AltStore installs it with a free Apple ID (ADR-019, replacing EAS). Since ADR-024 the same runners sign it and upload it to TestFlight. It's also the only option where everyday changes skip the cloud Mac: JavaScript reloads live from your PC, so the free macOS minutes go only to native changes. .NET MAUI's Mac-free route, Hot Restart, needs the paid membership and was removed in Visual Studio 2026. SwiftUI and Flutter need a cloud build for every change.
- **Context:**
  - iOS is required and web is required.
  - The best possible camera/barcode scanning matters most.
  - Development happens on **Windows**.
  - You don't mind what the front end is written in.
- **Decision:** Expo SDK 57 + TypeScript + Expo Router, one codebase for iOS and web; EAS cloud builds for iOS.
- **Alternatives:**
  - **.NET MAUI + Blazor Hybrid/Blazor Web:** C# everywhere, but iOS builds need a paired Mac, the multi-barcode camera ecosystem is thinner, and the web and mobile UIs diverge anyway.
  - **SwiftUI + a separate React/Blazor web app:** the best possible iOS (VisionKit `DataScannerViewController`), but it needs a Mac, means two codebases, and doubles the feature work.
  - **Flutter:** viable, but less web-friendly for table-heavy screens and a smaller ecosystem for our needs.
- **Consequences:**
  - No Mac needed.
  - Strong scanning through VisionCamera v5 + Apple Vision and Foundation Models via a small Swift module (ADR-017).
  - The front end isn't C#, so the generated OpenAPI client and CI keep the TypeScript side honest.
  - Android becomes cheap later.

## ADR-004: Self-hosted passwordless identity (OpenIddict + ASP.NET Core Identity)

- **Status:** Resolved (D2): OpenIddict + Identity kept; **sign-in methods amended by ADR-019**: setup code + passkeys on the web, QR pairing for the iPhone; no Sign in with Apple and no Google
- **Context:**
  - The App Store requires Sign in with Apple when social login is offered.
  - We want the best iOS sign-in UX and no per-user cost.
  - The user base may grow beyond the household.
- **Decision:** OpenIddict 7 OIDC server inside the API, with ASP.NET Core Identity for users. Sign-in with Apple, passkeys and Google (v1.1). No passwords.
- **Alternatives:**
  - **Microsoft Entra External ID:** managed, free tier, supports Apple/Google. Less control over the UX, and more configuration surface.
  - **Auth0 / Clerk:** good SDKs, but a third-party dependency and per-MAU pricing at scale.
  - **ASP.NET Identity bearer tokens (`MapIdentityApi`):** simple, but non-standard opaque tokens with weaker revocation.
- **Consequences:** We own token issuance, so key rotation, tests and auditing are on us (all covered in [07](07-authentication-and-authorization.md)). Moving to Entra later changes only the token authority the API validates against.

## ADR-005: Web app on the same origin with cookie auth (BFF pattern)

- **Status:** Proposed
- **Context:** Tokens held in browser JavaScript are exposed to any XSS.
- **Decision:** The API serves the Expo web build. The browser authenticates with an HttpOnly `__Host-` cookie, plus `SameSite=Strict` and an `X-CSRF` header. No CORS.
- **Alternatives:**
  - An SPA with OAuth code + PKCE in the browser: tokens in JS, plus CORS.
  - A separate static host (Static Web Apps) plus a proxy: more moving parts.
- **Consequences:** The simplest secure option. Web static assets are served by Kestrel, which is fine at this scale; a CDN can be added later.

## ADR-006: On-device barcode decoding

- **Status:** **Amended by ADR-017**: Apple Vision instead of ML Kit; no server-side ZXing
- **Context:** Scanning has to feel instant and work in basements without signal.
- **Decision:** VisionCamera v5 + ML Kit on device (multi-code per frame). The server only resolves codes to catalogue entries. Server-side ZXing.Net is used only for codes inside uploaded stills.
- **Alternatives:** Upload frames for server decoding (latency, bandwidth); Expo's built-in camera scanner (weaker multi-code support).
- **Consequences:** Offline queueing works naturally. Requires a development build (not Expo Go), which is fine; it's built on a GitHub macOS runner (ADR-019).

## ADR-007: Claude for photo identification

- **Status:** **Superseded by ADR-015** (2026-10-12). Claude is now an optional tier 4, off by default.
- **Context:** Book spines, VHS and loose cartridges often have no usable barcode. We need to read many titles from a shelf photo, identify single items from a close-up, and return structured data. For single items Claude also acts as the visual tie-breaker between candidate artworks (see ADR-013).
- **Decision:** Anthropic API, `claude-opus-5-5`, structured outputs, official C# SDK. Effort and model are tuned through the eval suite, and any move to a cheaper model is your call, backed by eval data.
- **Alternatives:**
  - Azure AI Vision OCR + heuristics: reads text, but can't tell a spine from a sticker and doesn't know what a title is.
  - On-device Apple Vision OCR only: same problem, but a good future pre-pass.
  - Claude through Microsoft Foundry: Azure billing, but some API features (such as server-side fallbacks) aren't available there. We can revisit if Azure-only billing matters to you.
- **Consequences:** About $0.05–0.12 per photo; budget breaker and quotas required; photos leave our boundary (EXIF stripped first, disclosed in the privacy policy).

## ADR-008: Azure Container Apps hosting

- **Status:** **Superseded by ADR-018** (2026-10-12): self-hosted on your PC.
- **Context:** .NET backend, managed identity, low cost, room to grow.
- **Decision:** Container Apps (Consumption) + Postgres Flexible B1ms + Blob + Key Vault + ACR, in one region, VNet-integrated; Bicep via azd; GitHub Actions with OIDC.
- **Alternatives:**
  - **App Service B1:** simpler, but no scale-to-zero, and revisions/traffic splitting are weaker.
  - **AKS:** overkill.
  - **Fly.io / Railway / a VPS:** cheaper or simpler, but no managed identity, and more do-it-yourself security work.
  - **Home server:** free, but exposes the home network and lacks backups/uptime.
- **Consequences:** About $30–45/month. Revision-based zero-downtime deploys with instant rollback.

## ADR-009: Provider abstraction and a learned local catalogue

- **Status:** Proposed
- **Context:** Free metadata sources each cover a slice, have quotas, and change terms. UPC → title is the weakest link.
- **Decision:** An `ICatalogProvider` port with a chain per media kind. Responses are cached. Confirmed barcode → release mappings persist locally and are tried first.
- **Consequences:** The catalogue gets better the more it's used. Providers can be swapped without touching the domain.

## ADR-010: Background jobs in-process on a Postgres job table

- **Status:** Proposed
- **Context:** Photo identification and pending lookups need durable async processing.
- **Decision:** A `BackgroundService` polling a `jobs` table with `FOR UPDATE SKIP LOCKED`, retries with backoff, and a dead-letter status.
- **Alternatives:**
  - Azure Service Bus or Storage Queues: an extra resource plus messaging semantics we don't need yet.
  - Hangfire: fine, but another dependency and dashboard to secure.
- **Consequences:** No new infrastructure; transactional enqueue (job + session update commit together). If throughput ever demands it, swap the job store behind the `IJobQueue` port.

## ADR-011: Real Postgres in tests

- **Status:** Proposed
- **Context:** The EF Core in-memory provider doesn't behave like SQL (constraints, `pg_trgm`, `jsonb`, concurrency).
- **Decision:** Testcontainers Postgres for Application, Infrastructure and Api tests, with one shared container per run and a Respawn reset per test.
- **Consequences:** Docker is required for `dotnet test`. Tests catch real SQL bugs. Slightly slower than pure unit tests, mitigated by keeping logic in the pure Domain.

## ADR-012: No MediatR, AutoMapper or FluentAssertions

- **Status:** Proposed
- **Context:** All three moved to commercial licences in 2025, and none of them is necessary.
- **Decision:** Plain handler classes injected into endpoints; explicit mapping (a Mapperly source generator if it ever gets tedious); Shouldly for assertions.
- **Consequences:** Fewer dependencies, no licence exposure, and the code is easier to step through.

## ADR-013: Cover recognition = Claude + a self-hosted visual index

- **Status:** **Superseded by ADR-017** (2026-10-12). No visual index and no Claude: Apple's model reads items, and Apple feature prints compare artwork on the phone.
- **Context:**
  - The user wants items identified from a picture of the item itself: loose cartridges, VHS sleeves and tapes, boxes, discs.
  - Text reading alone can't tell editions and regional variants apart, and gets weaker on worn labels.
  - Every snap costing an LLM call, even for something seen before, is wasteful.
- **Decision:** Two independent signals, then a rerank:
  1. Claude vision reads the item: title, platform from the shell shape, completeness, region, edition marks.
  2. A **visual index**: an image-embedding model (SigLIP 2 or CLIP, int8 ONNX) runs in-process with ONNX Runtime, and vectors are stored in **pgvector** (HNSW). It covers provider artwork, an optional per-platform seed, and every photo you confirm.

  A Claude **tie-break** call compares your photo with the candidates' artwork only when the two signals are close or disagree. Repeats of confirmed photos take a free fast path.
- **Alternatives:**
  - **Claude only:** simpler, but weaker on editions/variants, no free fast path, and every snap pays.
  - **Google Cloud Vision web detection:** good at naming famous covers, but sends photos to another third party, has a per-call cost, and is weak on loose carts. Could be added later as one more candidate source.
  - **Azure AI Vision multimodal embeddings / other managed embedding APIs:** managed, but region-limited, an extra service and key, and per-call cost.
  - **A trained classifier:** needs a labelled dataset we don't have. The confirmed-photo index gives most of the benefit with no training.
- **Consequences:**
  - ~~The API container grows to 1 vCPU / 2 GiB~~ No longer needed: queries embed on the phone, and a scale-to-zero job builds the index (ADR-015).
  - Embeddings get a model-version column and a re-index job.
  - The eval suite gains a cover set with per-kind top-1/top-3 targets.
  - Accuracy improves the more you use it, because confirmed photos join the index.

## ADR-014: One scanner, no modes

- **Status:** **Amended by ADR-029** (T0 auto-add permitted; lead decision 1, #341, 2026-10-26). Originally accepted (your direction, 2026-10-12)
- **Context:** An earlier draft had Barcodes / Cover / Shelf / Check modes. You want to open the camera and scan, and have the app work out what it's looking at.
- **Decision:** A single scanner screen.
  - Barcodes are read continuously on the device.
  - When no barcode is in view, an **auto-snap gate** (steady, sharp, title text or an item-shaped rectangle, a view not snapped before) takes a picture.
  - The **phone** splits each picture into items (text columns, rectangles) and identifies them on-device (ADR-015).
  - Every result carries ownership, which replaces Check mode. Nothing is added without Review → Add.
  - A shutter button remains as a manual override.
- **Alternatives:** explicit modes (rejected: extra decisions for the user, and the wrong mode gives bad results); always-on continuous AI on video frames (too expensive and slow); shutter-only pictures (one more thing to remember; auto-snap with a shutter fallback gives the best of both).
- **Consequences:**
  - The auto-snap gate is new, client-side logic and must be well tested; since recognition moved on-device (ADR-015), misfires cost nothing.
  - The API loses its `mode` and `kind` parameters, so it gets simpler.
  - A viewer role can scan (to check ownership) but not commit.

## ADR-015: On-device recognition first; LLMs optional

- **Status:** **Amended by ADR-017** (SigLIP/ONNX, pgvector and Claude removed; Apple frameworks only). Originally accepted (your direction, 2026-10-12: "as low cost as possible, without using an LLM if possible")
- **Context:**
  - Ingestion happens almost entirely on an iPhone, which has a Neural Engine, Apple Vision (text recognition, rectangles, feature prints) and, on iOS 27 Apple Intelligence devices, an on-device foundation model.
  - Sending every picture to a cloud LLM costs money per scan and sends photos of your home off the device.
- **Decision:**
  - Recognition runs on the phone, cheapest signal first:
    - barcodes
    - Apple Vision text
    - SigLIP 2 artwork embedding (Apache 2.0, ONNX Runtime + Core ML)
    - zero-shot kind/platform
    - local nearest neighbours
  - The server only matches **text and vectors** (trigram search, free provider APIs, pgvector). Photos never leave the phone in the default path.
  - Optional tiers for leftovers: tier 3, Apple's on-device model (free, iOS 27 + Apple Intelligence, confirmed in the M3 spike); tier 4, Claude (paid, **off by default**, capped).
- **Alternatives:**
  - **Cloud LLM first (the old ADR-007):** best on odd cases, but costs money per scan and photos leave the phone.
  - **Apple MobileCLIP / MobileCLIP2:** smaller and made for iPhone, but the weights are under a research-only licence, so excluded.
  - **Apple's built-in feature print for catalogue matching:** free, but the server can't compute it for reference artwork. Used only on-device for de-duplication.
  - **VisionKit Visual Look Up:** doesn't expose results to apps.
  - **A custom-trained detector or classifier:** needs labelled data we don't have; zero-shot + nearest neighbours gets most of the value.
- **Consequences:**
  - $0 AI per scan, and better privacy.
  - Faster results (no LLM round trip).
  - Offline matching for your own items and downloaded platforms.
  - A ~90 MB model download on first use, plus per-platform slices.
  - A small Swift module, compiled by EAS since development is on Windows.
  - The API container shrinks back to 0.5 vCPU / 1 GiB; a nightly job builds the index.
  - Accuracy on odd items is lower than with an LLM; the evals measure it and the optional tiers cover it.

## ADR-016: Apple's on-device model as the primary reader, where it qualifies

- **Status:** Proposed, and expected to pass: your scanning phone is an **iPhone 17 Pro** (D12), which qualifies. The M3 gate on that phone makes the final call. **Amended by ADR-019:** the Private Cloud Compute tier is dropped (it needs App Store distribution), and the on-device model must work in a free-signed app, checked in an M0 spike. **Spike answer (PR #5, 2026-10-14): yes.** In a free-signed AltStore install on iOS 27.2, the model reported `available` with `.vision` and `.guidedGeneration`, and read a book cover from an image into a `@Generable` struct in 2.64 s. Vision read the EAN-13 in 0.06 s and the text in 0.19 s.
- **Context:**
  - iOS 27's Foundation Models framework accepts images on the on-device model, with guided generation (`@Generable`), streaming and image-aware tool calling (WWDC26 sessions 241 and 237).
  - It's free, private and on-device, and it can do in one call what the Vision pipeline does with hand-written heuristics: split a shelf into items, read sideways spines, infer platform, edition and completeness.
  - Its limits:
    - Apple Intelligence devices only
    - small context (4–8K tokens)
    - small-model world knowledge, so it can invent titles
    - safety guardrails that may decline some covers
    - behaviour that can change with each iOS release
- **Decision:**
  - Two on-device engines behind one `RecognitionEngine` interface. The **Apple model engine** is primary on qualifying devices *if* it passes the M3 decision gate (accuracy +5 points over the Vision pipeline, p50 ≤ 2.5 s, < 1% invented titles surviving grounding, < 2% refusals, thermals OK).
  - The **Vision pipeline engine** is always built and is the per-snap fallback.
  - Both share the SigLIP artwork step and server grounding, and **the model never decides a match alone**.
  - Apple's **Private Cloud Compute** model becomes tier 3 for hard cases (free under 2M first-time downloads, if image input is confirmed). This makes Claude unnecessary for most users; it stays optional and off.
- **Alternatives:**
  - **Apple model only** (no Vision pipeline): simpler, but leaves older iPhones, the web and refusals with no reader.
  - **Vision pipeline only** (ADR-015 as written): works everywhere, but the hand-written heuristics will be weaker on messy shelves.
  - **Wait for Callstack's React Native binding:** it doesn't support images yet; our Swift bridge is one function and can be swapped later.
- **Consequences:**
  - Two engines to maintain, mitigated by one shared interface, contract and eval set.
  - A slightly larger Swift module, compiled by EAS.
  - An on-phone eval runner, since there's no Mac.
  - $0 per scan either way.

## ADR-017: iPhone-only recognition with Apple frameworks only

- **Status:** Accepted; PCC hard-case tier removed and builds moved off EAS by **ADR-019**. Narrow crop-storage exception granted by **ADR-030**. Shelf reading by an open model on the self-hosted server added by **ADR-033**. Originally accepted (your direction, 2026-10-12: "no vision work in the web app… only the Apple vision libraries on the mobile app… for simplicity and cost")
- **Context:** The plan had grown a cross-platform recognition stack:
  - ML Kit barcodes
  - SigLIP 2 via ONNX on phone and server
  - a pgvector artwork index with a nightly builder job
  - web photo scanning with server-side ZXing
  - an optional Claude tier

  With an iPhone 17 Pro and iOS 27's Foundation Models image input, Apple's frameworks cover the jobs that matter.
- **Decision:**
  - **Web app:** no camera, scanning or recognition. Browse, manage, typed search, CSV import.
  - **iPhone app:** Apple frameworks only.
    - Vision for barcodes, text boxes, rectangles and feature prints
    - Foundation Models (on-device) to read pictures
    - Foundation Models (Private Cloud Compute) for hard cases
  - **Server:** text matching only (trigram + free provider APIs). It stores opaque feature-print backups and never computes or compares them.
  - **Removed:**
    - ML Kit
    - SigLIP 2 / ONNX on phone and server
    - pgvector and the index-builder job
    - server-side ZXing and picture uploads for recognition
    - Claude and Anthropic entirely, along with `ai_usage` and the budget breaker
    - web scanning screens
- **Alternatives:** keep SigLIP + a vector index (catalogue-wide image search, at the cost of a model download, an index job and pgvector); keep Claude as an optional tier (better on odd cases, but a third-party dependency and a bill). Both can be re-added later behind the same interfaces if the evals show a real gap.
- **Consequences:**
  - $0 AI cost.
  - Fewer moving parts: no model files, no vector DB, no index job, no AI keys.
  - Photos never reach our servers for recognition.
  - The web app is simpler.
  - There's no image search across the whole catalogue; an item whose text can't be read and that you've never scanned goes to Fix it.
  - Recognition requires the iPhone app: iOS 27 with Apple Intelligence for the model engine, or the Vision text fallback otherwise.

## ADR-018: Self-hosted on your gaming PC, reached through Tailscale

- **Status:** Accepted; distribution and auth amended by **ADR-019** (no paid Apple membership), and distribution again by **ADR-024** (TestFlight). D13 settled: the PC stays on 24/7, as it already does for Plex, ErsatzTV and Jellyfin. Originally accepted (your direction, 2026-10-12: "This is going to be a self hosted app")
- **Context:**
  - The app is personal and self-hosted.
  - The PC (Windows 11 Pro, i9-13900KF, 32 GB RAM, RTX 4070 Ti, plenty of disk) already runs Docker and Tailscale.
  - The iPhone needs to reach the server from anywhere, including thrift stores over cellular.
- **Decision:**
  - **Docker Compose** on the PC: `api` (.NET 10, serves the API and web app), a one-shot `migrate`, `postgres:17`, a `files` volume, the standalone **Aspire Dashboard**, and a nightly `backup` job.
  - **Tailscale** for access: `tailscale serve` provides HTTPS on `<pc>.<tailnet>.ts.net`. Nothing is exposed to the internet, and the API binds to `127.0.0.1`.
  - **CI** on GitHub-hosted runners → GHCR. A **self-hosted runner limited to the deploy job** on `main` pulls, migrates, restarts and smoke-tests. *(Replaced by a pull-based deployer in ADR-022.)*
  - **iPhone distribution:** TestFlight internal testing (or ad hoc). No App Store listing.
  - **Auth:**
    - native Sign in with Apple + token exchange on the iPhone, with no redirects;
    - web sign-in by a pairing code from the phone, then a passkey;
    - no Google sign-in;
    - the first account is the owner, and others join by invite.
  - **Offline "do I own this?"** moves into v1, so the PC being off doesn't break thrift-store checks.
  - **Backups:** nightly to a second drive, weekly encrypted off-site, restore drills, BitLocker.
- **Alternatives:**
  - **Azure (ADR-008):** managed and always on, but $30–40/month and more moving parts.
  - **Port forwarding + a domain + Let's Encrypt:** public exposure of a home server, with more attack surface.
  - **Cloudflare Tunnel:** good if public access is ever needed (share links, family without Tailscale); kept as a later option.
  - **Native Windows services instead of Docker:** they survive logouts, but lose parity with CI and dev.
- **Consequences:**
  - $0 hosting, and your data stays at home.
  - Availability depends on the PC being on (D13); the phone works offline for scanning and ownership checks.
  - You become the ops team: updates, backups, disk health. The backup heartbeat and restore drills keep that honest.
  - Azure-specific pieces are gone from the plan: managed identity, Key Vault, Container Apps revisions, Bicep, App Insights.
  - The GPU is unused for now, and is a free upgrade path if the evals ever argue for server-side models.

## ADR-019: $0 total: free Apple ID, sideloading, and pairing-based sign-in

- **Status:** Accepted (your direction, 2026-10-12: "I'm trying to spend 0 money here"). **Distribution and cost superseded by ADR-024** (2026-10-22: the Apple Developer Program is paid for, and the app ships through TestFlight). The pairing-based sign-in below still stands.
- **Context:** The only remaining spend was the Apple Developer Program ($99/yr), needed for EAS device builds, TestFlight, Sign in with Apple, push notifications and Apple's Private Cloud Compute model.
- **Decision:**
  - **Build** unsigned `.ipa` files on GitHub Actions macOS runners (free; unlimited since the repo went public, ADR-022).
  - **Install** with **AltStore**: AltServer runs on your PC, signs with your free Apple ID, and re-signs weekly in the background over home Wi-Fi. Sideloadly is the manual alternative.
  - **Auth without Apple sign-in:**
    - a one-time setup code creates the owner with a **passkey** (web);
    - iPhones are **paired by QR code** (a single-use, 2-minute token → a device-bound, rotating refresh token);
    - an optional **Face ID app lock** (LocalAuthentication);
    - recovery is a CLI command on the PC.
  - **Dropped:** Sign in with Apple, push notifications (results wait in the app; backup alerts by email), Apple Private Cloud Compute (hard cases go to Fix it), EAS Build and TestFlight.
  - **Off-site backups** go to Backblaze B2's free 10 GB or a free OneDrive.
  - **Day-one M0 spike:** prove that the on-device Foundation Model + Vision work in a free-signed app on your iPhone 17 Pro.
- **Alternatives:** pay $99/yr (TestFlight, Sign in with Apple, push, PCC); make the repo public (unlimited macOS minutes); SideStore (on-device re-signing, more setup).
- **Consequences:**
  - **$0 total.**
  - Weekly re-signing, handled automatically at home.
  - Limited to 3 sideloaded apps.
  - Developer Mode stays on.
  - Build budget of ~8–12 native builds a month.
  - If Apple tightens free provisioning, the $99 membership is a drop-in fallback with no code changes.

## ADR-020: Household sharing in v1

- **Status:** Accepted (your direction, 2026-10-12: "Family sharing should be in v1")
- **Context:** The data model, roles and authorization-matrix test were already multi-user. Only the invite flow, the members UI and onboarding were deferred to v1.1.
- **Decision:**
  - One library per household, owned by you. Family members join it by **invite** (link + QR code, single use, 7 days, revocable), as **Editor** or **Viewer**.
  - Each member creates their own passkey through the invite and pairs their own iPhone. No shared accounts.
  - Members are managed on the web (owner only). Items show who added them.
  - Removing a member revokes their devices and sessions at once.
  - Family reach the PC through Tailscale: the free plan allows 6 users, and an ACL limits them to the app's HTTPS port.
  - Family install the app from TestFlight as internal testers (ADR-024; it was AltStore with their own free Apple ID until then), or use only the web app.
  - It lands in **M4**, which grows from ~2 to ~3 weeks.
- **Alternatives:**
  - One shared account: no attribution, and you can't revoke one person.
  - Separate libraries with sharing between them: needs a library switcher and more UI, with no benefit for one household.
- **Consequences:**
  - v1 is about 15 part-time weeks instead of 14.
  - Concurrent edits are real now, so the ETag/412 path gets a friendly prompt.
  - Each family member's phone needs your home Wi-Fi weekly for re-signing, or SideStore.

## ADR-021: Delivery by parallel agents in waves

- **Status:** Accepted (your direction, 2026-10-12: the estimates were "insanely long for something that will be entirely vibe coded")
- **Context:** The 15-week estimate assumed one person writing code with an assistant. Agents write code quickly, so the real constraints are:
  - merge conflicts in shared files;
  - verifying code nobody reads line by line;
  - your time on the iPhone;
  - the iOS build budget;
  - your Claude plan's usage limits.
- **Decision:**
  - **Five waves.** Wave 0 is a serial foundation that front-loads everything shared: the whole schema, the whole API contract with stubbed endpoints, wiring, app routes, mocks and fakes. Waves 1–4 run 4–6 builder agents at a time, each in its own git worktree.
  - **A lead agent** writes briefs as GitHub issues, integrates and merges one PR at a time, and owns the hot files.
  - **Every PR gets a verifier agent**, including a mutation-testing check.
  - **Locked tests** cover auth, identifiers/scoring and migrations.
  - **iOS builds are lead-only, at most daily.** Recognition prompts and thresholds are runtime-tunable, so tuning needs no build.
  - **You approve wave plans and test at checkpoints.** You don't review code.
- **Alternatives:**
  - One agent working serially: simpler, but slow.
  - Fully autonomous back-to-back waves: possible later (D16).
  - Cloud agents: they can't reach your Docker or tailnet.
- **Consequences:**
  - ~2–3 weeks to v1 instead of ~15.
  - Wave 0 is heavier and has to land before anything runs in parallel.
  - Quality rests on automated gates rather than human code review, so those gates are themselves tested early: the authorization matrix and architecture tests exist from the first commit.

## ADR-022: Public repository

- **Status:** Accepted (your direction, 2026-10-13: "Make the repo public")
- **Context:** A private repo gets ~200 free macOS minutes a month, about 8–12 iOS builds. With parallel agents (ADR-021), that was the tightest budget. On public repos, GitHub's standard runners are free with no minute limits.
- **Decision:** the repo is public, with these guards:
  - **No self-hosted runner** (a fork's PR could run code on it). A **pull-based deployer** on your PC deploys only images whose build attestation shows they were built by this repo's workflow from `main`. This replaces the runner in ADR-018.
  - **Fork PRs** need your approval before workflows run. They run with read-only tokens and no secrets.
  - **No secrets, photos, eval set, backups or real library data** in the repo. Secret scanning and push protection are on.
  - **Agents treat other people's issues, PRs and comments as untrusted data.** Briefs come only from you or the lead.
  - **GHCR images are public too.** They contain no secrets or data.
- **Alternatives:** stay private with a budget of ~8–12 builds a month; a paid plan (ruled out by $0).
- **Consequences:**
  - CI and iOS builds are unlimited and free.
  - Anyone can read the code and the plan.
  - Deploys lag a merge by up to ~2 minutes (the deployer's poll interval).

## ADR-023: Spend tokens only where judgement matters

- **Status:** Accepted (your direction, 2026-10-13: "4 agents is good but I want to do everything I can to minimize token usage")
- **Context:** With 4 agents at once, your Claude plan's usage limits are the binding budget.
- **Decision:**
  - **Model tiers per brief:** Haiku (mechanical, low effort), Sonnet (the default, medium effort), Sonnet at high effort for lead planning and the locked areas. **No Opus** (your call, 2026-10-13: "keeping it to Claude with haiku and sonnet").
  - **No tokens on boilerplate:** generators and formatters write it.
  - **A Wave 0 reference slice** that briefs say to copy.
  - **Quiet test output** through `scripts/check`.
  - **Small contexts:** a short root `CLAUDE.md`, per-folder rules, deny-read on build output and generated code, a fresh lead session per wave, at most 2 fix rounds.
  - **Cheaper verification:** CI first; the verifier sees the diff only; no verifier for docs- and config-only PRs.
  - **Local models** (Ollama on your GPU) are trialled once, in Wave 1, for chores. GitHub Copilot Free is your own autocomplete. ChatGPT/Codex isn't used in the build.
- **Alternatives:**
  - Opus everywhere: best quality, but it exhausts the limits fastest.
  - Local models as builders: $0, but too unreliable for multi-file agentic TDD on a 12 GB GPU.
  - A mix of vendors: more free quota, but two sets of conventions to maintain.
- **Consequences:**
  - The same plan uses much less of your limits.
  - The lead owns tier choices and adjusts them after each wave, based on first-time pass rates.

## ADR-024: Apple Developer Program and TestFlight instead of AltStore

- **Status:** Accepted (your direction, 2026-10-22: you paid for the Apple Developer Program; "switch from AltStore to official Apple Developer account"). **Amends ADR-019:** distribution and the cost line change; pairing-based sign-in stays.
- **Context:**
  - AltStore worked (the spike and v1.0 ran on it), but it came with a 7-day signature that only renewed at home, Developer Mode, 3 apps per Apple ID, AltServer plus iTunes and iCloud on the PC, and a separate Apple ID setup for each family member.
  - The paid membership was ADR-019's named fallback. Now that it is paid for, the cheapest route in time and moving parts is Apple's own beta channel.
- **Decision:**
  - **Distribute through TestFlight internal testing.** You and your family are testers in one internal group with automatic distribution, so new builds install and update on their own. Builds are uploaded as *internal testing only*, so they can never go to external testers or the App Store.
  - **Sign in CI.** On each `v*` tag, `ios-build.yml` signs with an **Apple Distribution certificate** and an **App Store provisioning profile**, then uploads with an **App Store Connect API key** (App Manager role, not Admin).
    - All three live as secrets in a GitHub **environment** (`testflight`) that only `main` and `v*` tags can use. Pull requests never see them.
    - The certificate is made on Windows with .NET only: `deploy/apple/New-SigningRequest.ps1` writes the key and request, and `deploy/apple/Publish-SigningSecrets.ps1` checks the pieces match and stores them. The private key never leaves `C:\CollectionMaxxing\secrets\apple` except as the encrypted `.p12` secret.
    - A local Expo config plugin switches only the Release configuration of the app target to manual signing when CI passes a team and a profile. Local and unsigned builds stay as Expo makes them.
  - **Keep builds alive.** A TestFlight build stops opening 90 days after upload, so the same workflow rebuilds the latest release on the 1st of every other month. It also warns 30 days before the certificate expires and fails once it has.
  - **Export compliance:** `ITSAppUsesNonExemptEncryption` is `false` (HTTPS only), so builds don't stop at the compliance question.
  - **Retire the self-hosted `.ipa`.** A TestFlight-signed app can't be installed any other way, so these go: the deployer's `.ipa` sync, the `/api/v1/app/ipa` routes, the web download, and the iPhone "update ready" banner. TestFlight notifies and updates instead. Settings → Get the iPhone app now explains TestFlight.
  - **Unchanged:** QR pairing and passkeys (ADR-019, [07](07-authentication-and-authorization.md)), on-device recognition only (ADR-017), the self-hosted server (ADR-018).
  - **Still not adopted**, although the membership now allows them:
    - Sign in with Apple: pairing already works.
    - Push notifications: results wait in the app.
    - Associated domains, which passkeys inside the app would need: Apple's CDN fetches the association file from the public internet, and the server is only on your tailnet.
    - Private Cloud Compute: recognition stays on the phone.
- **Alternatives:**
  - **Ad Hoc builds served from the PC:** one-tap install over Tailscale, signed for a year. But every phone's UDID has to be registered and the app rebuilt when a phone is added, and updates stay manual.
  - **Keep AltStore:** free, but it keeps every limit above, and the membership is paid for anyway.
  - **The App Store:** review can't reach a private tailnet server, and the app isn't meant for strangers.
  - **Xcode cloud signing with only an API key:** fewer secrets, but it needs an Admin key in CI and creates a new development certificate on every run.
  - **fastlane match:** a second private repo and a Ruby toolchain for one certificate.
- **Consequences:**
  - **$99/yr**, the only paid item. Everything else stays $0.
  - No Developer Mode, no weekly re-sign, no AltServer, iTunes or iCloud on the PC, and no app limit. Installs and updates work away from home.
  - **Family:**
    - Each family member is an App Store Connect user with the Marketing role, limited to this app (Apple allows up to 100 internal testers).
    - Removing someone from the library and removing them from App Store Connect are two separate steps; the runbook lists both.
  - **Yearly chores:** renew the distribution certificate (about 10 minutes, `deploy/runbooks/iphone-app-testflight.md`). The API key doesn't expire.
  - **Moving over:** installing from TestFlight is a fresh install, so each phone pairs again once. Old AltStore installs keep working until their signature lapses.
  - **What Apple sees:** each build, and any crash reports or feedback a tester chooses to send. No library data leaves the PC.

## ADR-025: Auth0 for sign-in; our API keeps authorization

- **Status:** **Accepted** (your direction, 2026-10-22: "switch to Auth0", with Google, Apple and other linked accounts, cached logins and standard OAuth; plan approved the same day with D-7 = wipe and start fresh). The plan is [14](14-auth0-migration.md). It **amends ADR-019 and ADR-024**: pairing-based sign-in and "no third-party identity providers" end.
- **Context:**
  - Logins don't last. The web cookie dies after 8 idle hours, and a phone that loses its refresh token has to pair again with a QR code from the web.
  - The phone signs in through a custom grant on our own OpenIddict server. We own its keys, their yearly rotation, refresh rotation and replay handling.
  - There's no Google or Apple sign-in, and each new kind of client means more ceremony code of our own.
- **Decision:**
  - **Auth0 (Free plan) signs people in** through Universal Login with Google and Sign in with Apple. Standard Authorization Code + PKCE on the iPhone (`react-native-auth0`, with the rotating refresh token in the Keychain). On the web, the API runs the OIDC code flow itself and keeps today's `__Host-cm` cookie, so the browser never holds a token.
  - **The API keeps authorization.** It uses Microsoft's own OpenIdConnect and JwtBearer handlers (no Auth0 SDK on the server). An Auth0 identity maps to our user through a `user_logins` link. An unlinked identity gets nothing. Linking happens only through the setup code, an invite, "Add a sign-in method" while signed in, or a recovery code. Library roles, the authorization matrix and the deactivation check don't change.
  - **Tenant configuration is code** (`deploy/auth0/`, applied with the Auth0 CLI by `Apply-Auth0.ps1`). Secrets stay in the PC's secrets folder.
  - **One clean cutover** (your direction, 2026-10-22: "revoke everything and start fresh", since the app hasn't had real use yet). One release removes OpenIddict, passkeys and pairing, and revokes every old sign-in, session, setup code and pending invite. The database and photo files are wiped (a `pre-auth0` backup is kept), so the server restarts as a fresh install, and the owner sets it up again with the setup code. There's no transition period and no linking of old accounts.
- **Alternatives:** keep OpenIddict and add ASP.NET external logins; self-host Keycloak, Zitadel or Authentik; Clerk, Firebase or Supabase Auth; tokens in the browser with `auth0-react`. See [14](14-auth0-migration.md#alternatives-considered).
- **Consequences:**
  - Still $0: Auth0 Free, a Google OAuth client, and Sign in with Apple, included in the Apple membership.
  - Signing in needs the internet and Auth0. A browser that's already signed in doesn't; a phone refreshes through Auth0 once an hour.
  - Auth0 holds each person's name and email from Google or Apple. Library data never leaves the PC, and account deletion deletes the Auth0 user.
  - About 6,000 lines of auth code, the PFX certificates and their yearly rotation go away.
- **2026-10-23 note: revocation uses grants.** Building AUTH-2 showed that the Free plan refuses Auth0's refresh-token endpoints. "Sign out all iPhones" therefore deletes the person's grants (`delete:grants`), together with `users.tokens_not_before` to refuse access tokens already issued. One phone can't be revoked alone, which was the fallback this ADR already allowed. Google stays in "Testing" with test users, and Sign in with Apple uses a separate primary App ID for its Services ID.

## ADR-026: Onboarding: every sign-in is an account; people create or join libraries

- **Status:** **Accepted** (your answers to D-1 to D-7 in [15](15-onboarding.md#decisions), 2026-10-23). It **amends ADR-025**: an identity Auth0 vouches for is no longer refused until something links it.
- **Context:** at the Wave 6 cutover, signing in with an identity that wasn't linked yet led to "This account isn't part of a library". Setup and joining both had to be chosen *before* going to Auth0, and the plain **Sign in** button could never create anything. You expected to be asked whether to join a library or create your own.
- **Decision:**
  - **Your first sign-in creates your account.** On the web at `/signin-oidc`, and on the iPhone at the first API call, with the name and email from Auth0. Nothing is matched by email.
  - With no libraries yet, you land on **Welcome**: **Create your library**, **Join a library** (an invite link or a short code) and **Use another account**.
  - Anyone signed in can create libraries, up to 3 they own. Joining needs an invite, which never grants Owner.
  - Removing a member, or leaving, ends only that membership. The setup code and `/setup` go away. The recovery code links to a named account.
- **Alternatives:**
  - Keep the separate setup button and only improve the not-linked copy.
  - A pending identity with no account until create or join (this plan's first draft). It's more moving parts: a sealed cookie and a bearer policy just for onboarding.
  - "Ask to join" requests instead of invites (not now).
- **Consequences:**
  - The library switcher, `POST /api/v1/libraries`, invite codes and "Leave library" arrive.
  - The authorization matrix gains a "signed in, no libraries" actor.
  - `account.not_linked` goes, and so do the one-library helpers (`OwnerExistsAsync`, `FindOwnerAsync`).

## ADR-027: A multi-user web app; the PC is only a development host

- **Status:** **Accepted** (your direction, 2026-10-23: "Consider the backend and front end an app that will be running on the web just like any other web site"). It **amends ADR-020**: libraries belong to people, not to a household server.
- **Context:** v1 was planned as one household's library on your own PC. You intend CollectionMaxxing to become a hosted product. The PC hosts it now only because that costs nothing while we build it.
- **Decision:**
  - The back end and the web app are an ordinary multi-user web app. People have accounts, own libraries and share them by invite as Editor or Viewer.
  - **Nothing in the app belongs to whoever runs the host.** There's no server admin, setup code or server-wide settings. Limits are configuration.
  - Code and reviews assume the app is on the open internet. Tailscale is a development-time wall only.
  - Host tools (the API's `--recovery-code` and `--dev-tools` commands, the deployer, backups) stay outside the app.
- **Alternatives:** stay self-hosted for one household with a server admin role (the first draft of [15](15-onboarding.md)).
- **Consequences:**
  - Wave 7 removes the one-library assumptions ([15](15-onboarding.md)).
  - Moving to a cloud host is a later decision, with its own cost, because ADR-024's Apple Developer Program is still the only paid item.
  - Multi-tenant concerns (rate limits, per-account caps, account deletion) are reviewed as product features, not household extras.

## ADR-028: Unistyles 3 as the app styling layer

- **Status:** **Accepted** (styling spike, #305, 2026-10-25).
- **Context:** the app's hand-rolled StyleSheet styling needs a theming layer that keeps `src/theme/tokens.json` the single source of truth, keeps the `cm-design` lint ratchet enforcing, and migrates mechanically. The spike prototyped the Library screen on Uniwind and Unistyles 3 (full comparison: `app/docs/styling-spike.md`).
- **Decision:** the app migrates to `react-native-unistyles` 3.x, primitives first, then tab screens, then pushed screens as they are touched; un-migrated screens keep working throughout. Entry becomes `index.ts` (required so `StyleSheet.configure` runs before Expo Router loads routes).
- **Alternatives:**
  - **Uniwind** — rejected: tokens duplicated into CSS (or a new codegen step), class strings invisible to the design ratchet, no documented jest story, and its C++ engine is a paid tier the zero-cost rule forbids.
  - **Component kits** — rejected per the issue's prior research.
  - **`@expo/ui`** — rejected: experimental web support while web is first-class, and almost nothing to replace (one `Modal`, zero switches/pickers/sliders).
- **Consequences:**
  - One dependency (`react-native-unistyles`), setup files (`babel.config.js`, `index.ts`, `src/theme/unistyles.ts`, `src/app/+html.tsx`, jest `setupFiles`).
  - Migration must stay pixel-identical (Playwright visual snapshots) plus a TestFlight smoke.

## ADR-029: T0 barcode auto-add amends ADR-014 (lead decision 1)

- **Status:** **Accepted** (lead decision, #341, 2026-10-26; amends ADR-014).
- **Context:** ADR-014 requires Review → Add for everything. The scan-overhaul design (docs/16, §6) and the owner's intent (#334) specify confidence-tiered commit: a barcode with exactly one database hit should add immediately with Undo, since an identifier pins the edition.
- **Decision:** a T0 result (normalized identifier → exactly one release, not exact-owned unless the session opted into copies) auto-adds with beep/haptic, receipt row, 10 s Undo, SSE `candidate.auto_committed`, and session `autoCommitTiers` (default `["T0"]`). The series-volume veto stays a hard guardrail (ambiguous series cases always T2).
- **Alternatives:** keep Review → Add for barcodes (rejected: contradicts the owner's stated turn-key intent; barcode identity is edition-proof); auto-add without Undo (rejected: no recovery from mis-scans).
- **Consequences:**
  - ADR-014's "Nothing is added without Review → Add" now reads "except T0 auto-add".
  - Undo must remove exactly the auto-added rows and retract learned barcodes.

## ADR-030: Narrow crop-storage exception to ADR-015/017 (lead decision 2)

- **Status:** **Accepted** (lead decision, #345, 2026-10-26; narrows ADR-015/ADR-017).
- **Context:** provisionals for unreadable spines need their segment crop retained and linked so review is visual ("this crop → this entry: correct?"); crops exist phone-only today.
- **Decision:** segment-crop JPEGs (multipart, ≤ 1 MB, sanitized, `AssetKind.ScanPhoto`) may upload to the self-hosted household API, ONLY for kept T2/provisional rows — never for auto-resolved successes. Recognition itself stays on-device per ADR-017; no third-party services; cascade-delete with the provisional.
- **Alternatives:** phone-only crops (rejected: provisionals reviewed on web or after reinstall would lose their visual anchor); upload all crops (rejected: pointless bytes for successes).
- **Consequences:**
  - ADR-017's "Photos never reach our servers for recognition" still holds — these bytes are stored evidence, never recognition input.
  - The upload path needs a test proxy proving successes never upload.

## ADR-031: Game product codes from a CC-BY-SA serial list (owner decision)

- **Status:** **Accepted** (owner decision, 2026-10-30; written by the lead).
- **Context:** cartridge labels and discs print a product code (`SNS-ADNE-USA`, `NUS-NSME-USA`, `SLUS-00594`) that Vision OCR reads exactly, while stylised label art defeats both OCR and the on-device model. In the 2026-10-30 eval neither SNES cartridge was read by any engine, yet Vision read both codes. The catalogue providers (IGDB) do not record product codes.
- **Decision:**
  - We bundle a product code → title + platform table, generated from [libretro-database](https://github.com/libretro/libretro-database). It uses `metadat/serial/*.dat` for cartridge systems and `metadat/redump/*.dat` for disc systems. That data is licensed CC-BY-SA-4.0, and we pin it to a commit.
  - The table lives in its own folder with its licence and attribution. A script regenerates it; nobody edits it by hand.
  - The phone pulls codes out of the Vision text it already reads.
  - The server turns a code into a title and platform, then finds the release in the catalogue as it does for any read.
  - It is free and adds no service. Recognition stays on the device (ADR-017).
- **Alternatives:**
  - IGDB: rejected, because it has no product codes.
  - MobyGames: rejected, because its API is paid.
  - No-Intro or Redump downloads directly: rejected, because their redistribution terms are unclear.
  - No lookup: rejected, because cartridges would stay unreliable.
- **Consequences:**
  - The table file is CC-BY-SA-4.0, so attribution and share-alike apply to the table, not to our code. Its README credits libretro-database and names the pinned commit.
  - A code resolves only within its own platform.
  - A code printed with a region suffix (`SNS-8C-USA`) also matches the list's shorter form (`SNS-8C`).
  - Updating the table is a reviewed PR that regenerates it from a newer pinned commit.

## ADR-032: The M3 decision is made; the gate now measures what ships (owner decision)

- **Status:** **Accepted** (owner decision, 2026-10-31; written by the lead). Settles the M3 gate in docs/02 ("The M3 gate"). Which engine reads is replaced by ADR-036; the bars stand.
- **Context:**
  - docs/02 made M3 a decision gate: the Apple model ships as primary if, alone, it meets the bars; if it misses, the Vision text engine becomes primary and the model handles only what Vision can't resolve.
  - On the golden set the model missed badly on shelves. On the two original book shelves it found 1–3 of 17 per shelf while Vision found 15–16, it took about 19 s a shelf, and every wrong automatic add came from titles it invented.
  - The fallback was adopted: shelves show Vision's items first, and the model adds only the items Vision has none for. Those items are unconfirmed, so they go to review and are never added automatically (#555, #565).
  - On single covers the model stays primary, with Vision's cover checks correcting format, kind and game codes.
  - The gate kept measuring the model alone, a setup the app no longer uses. For example, it reported 57% automatic-add accuracy in a run where the app's own adds were 3 of 3 right.
- **Decision:**
  - The eval's pass/fail gate measures the **combined row**, which is what the app shows. On a shelf that is Vision's items plus the model's unconfirmed additions; on a single cover it is the model's read with the cover checks.
  - The bars in docs/02 are unchanged.
  - The model-only and Vision-only rows stay in the report for diagnosis.
  - The "model beats the Vision text engine" measure is reported but is no longer part of the gate, because the question it answered is settled.
- **Alternatives:**
  - Keep the model-only gate: rejected, because it measures a configuration that doesn't ship.
  - Drop the gate: rejected, because the bars are still the right bar for the product.
- **Consequences:**
  - Gate results before and after this change aren't comparable. The first report after the switch says so.
  - The model's own shelf accuracy is no longer a gate. A later change that makes the model worse on shelves shows up only through the combined row.

## ADR-033: An open vision-language model on the self-hosted server reads shelf photos (owner decision; amends ADR-017)

- **Status:** **Accepted** (owner decision, 2026-11-10; written by the lead). Amends ADR-017's "Apple frameworks only" and its "photos never reach our servers for recognition" for shelf photos. Spike and numbers: #792. Not built yet; the build issues link back here.
- **Context:**
  - On the 20 golden shelf photos (358 titles: 245 books, 101 films, 8 TV, 4 games; run 01a1c62d, build 165) the scanner gets 256 right. Book spine top-1 is 82.04% against a bar of 88%, and about half the films are right.
  - Every Apple Vision route was measured and closed (#637, #781, #788): title rules, spine crops, tiles and full resolution each reach a handful of titles at most. The on-device model reads 65 of the 358 titles in full, invents titles, and changes its read between runs.
  - On 2026-11-10 the owner reopened ADR-017: open-source models are welcome on the PC (RTX 4070 Ti, 12 GB) or the phone, as long as they are free.
  - The spike ran open models on the PC against the same photos. Titles read in full, items paired one to one with the truth:

    | Read | Titles (358) | Books (245) | Films (101) | Reads not in the truth | Seconds per photo |
    |---|---|---|---|---|---|
    | Scanner items today (Apple Vision) | 199 | 162 | 33 | 114 | about 1 |
    | Apple on-device model | 65 | 35 | 29 | 125 | about 7 |
    | Qwen3-VL 8B (Q4_K_M), on the PC | 306 | 215 | 85 | 41 | 10.9 (5.7 with plain-line output, which reads 300) |
    | Qwen3-VL 2B (Q8_0), on the PC, longer prompt and a repeat penalty | 264 | 179 | 79 | 37 | 4.4 |
    | PP-OCRv5 text lines (Apple's lines: 207) | 158 | 136 | 22 | | |

  - The 8B model gave the same items on a second run for 20 of 20 photos, and read 11 of the 12 single-cover titles in full; the twelfth, a game box, lost its number ("IV").
  - Its reads and today's right rows only partly overlap: together they cover 331 of the 358 titles (books 236 of 245).
  - Put through the server's matching in a scratch copy (Open Library asked for real; Google Books and TMDB answering anything not cached with "nothing found", so the figures understate), the 8B model alone gets 269 of 319 rows right, against 256 of 344 for today's readings in the same scratch copy. Used as the model engine in today's merge unchanged it gets 280 of 401, with books at 216 of 245 (88.2%, one title over the bar) and films at 61 of 101. Precision falls from 74.4% to 69.8% (121 rows wrong or unmatched, against 88), so the merge needs work before the reader ships in the combined row.
- **Decision:**
  - **Shelf photos may be read by an open-source vision-language model on the self-hosted server's own hardware.** The first model is Qwen3-VL 8B Instruct (Apache-2.0), 4-bit GGUF, served by llama.cpp's server. The API reaches it through a configured OpenAI-compatible endpoint: no model code in the API, and the model, its settings and the prompt are configuration.
  - **The phone sends the shelf still to the server that hosts the library** (owner's go-ahead, 2026-11-10): at most 2048 px on the long edge, metadata stripped, read in memory and thrown away, as `:verify-cover` already does. Today that server is the owner's PC; for any other account it is the host's machine, and About must say so. Nothing goes to a third-party service.
  - **It is optional.** With no reader configured (a host without a graphics card, or the reader unreachable), the scanner works as it does today. Apple Vision's read still shows at once; the server's read upgrades the list when it arrives.
  - **The model's title stays a search query, never an answer.** Matching against the catalogue is unchanged.
  - **Evals:** the server reads the golden shelf photos with the configured reader itself and reports that as its own row, so a reader experiment needs no phone run.
  - **Cost stays $0:** free weights on the owner's graphics card. Each model or runtime download still needs the owner's go-ahead (name, source, size).
- **Alternatives:**
  - An open model inside the iPhone app (the 2B model through llama.rn): kept as a later option. It read 264 titles on the PC, but its speed on the phone is unmeasured, it adds about 2.7 GB to download in the app as measured (a smaller 4-bit file is unmeasured), and every experiment costs a TestFlight build and a phone eval run.
  - A plain OCR engine (PP-OCRv5): rejected. It read fewer titles in full than Apple Vision's text lines do (158 against 207).
  - Other models: Qwen3-VL 4B read up to 287 titles (277 with the 8B model's settings). With those settings the 4B and 2B models repeat one title until the token cap on 3 of 20 photos each, and the 8B model did it once with the longer prompt and once when asked for boxes, so the reader needs a token cap, a repeat guard and a timeout. MiniCPM-V 4.5 failed in this runtime (token cap on 16 of 20 photos).
  - Asking the model for a box around each item: 288 titles in 17.5 seconds a photo and 65 reads not in the truth, against 306, 10.9 and 41, so the first build asks for no boxes.
  - Higher resolution, tiles, a longer prompt: measured, no gain worth the time (3072 px: 4 more titles for twice the time; 2 x 2 tiles: 35 fewer).
  - Ternary (1.58-bit) models: none was found that reads printed text and runs in llama.cpp.
  - Stay Apple-only: rejected. No measured route reaches the bars.
- **Consequences:**
  - docs/02 and docs/08 said photos stay on the phone during recognition. A shelf snap will go to the server that hosts the library when a reader is configured, and About must say so. docs/00, docs/06 and the threat table in docs/08 (one read at a time, a rate limit, the reader reachable only from the API) change when it is built.
  - The PC's graphics card is used: about 7 GB while the model is loaded, on top of about 2.4 GB the PC already uses, of its 12 GB. So the reader loads on demand and unloads when idle (llama.cpp's server has an idle timeout; the spike did not exercise it). The model is two files, 6.2 GB on disk.
  - A shelf read takes 6 to 11 seconds on average on the PC (up to 23 on the fullest shelf, plus about 8 to load the model after it has been idle), against under 1 second for Apple Vision, which is why Apple's read shows first.
  - Hosting the app for other people (ADR-027) without a graphics card means they get today's Apple-only reading.
  - The matching figures above understate. The real ones come from the server-side eval row, which uses the PC's provider keys. The gate's bars (docs/02) are unchanged; the combined row is re-baselined when the reader ships in it (docs/09).
  - Newer models (Qwen3.5-9B, GLM-4.6V-Flash) can be tried against the same photos by changing configuration, once the owner approves each download; whether llama.cpp reads pictures with Qwen3.5 is not verified.

## ADR-034: With a shelf reader set up, the gate reads its shelf measures from the server-first row (applies ADR-032 to ADR-033)

- **Status:** **Accepted** (2026-11-28; written by the lead). No new owner decision: it applies the owner's rule in ADR-032, "the gate measures what ships", to what ADR-033 shipped. Built in #856.
- **Context:**
  - Since TestFlight build 168 the app sends each shelf snap to the server that hosts the library when a shelf reader is set up, and shows the server-first row once the read arrives (ADR-033). Single covers stay on the phone's combined row.
  - The gate kept judging the phone's combined row on shelves. On the build-175 run (run 01a223c0, iOS 27.3) it reported book spine top-1 77.55% while the shelf rows the app shows scored 93.47%.
  - The regression check left both server rows out, so a server change that broke the shelf rows the app shows would have passed.
  - iOS 27.3 changed what Apple's text reader returns for the same photos (#841, #842). The phone's own shelf rows fell for a reason no setting undoes, which makes judging them as "what ships" more misleading still.
- **Decision:**
  - When a run has a `server_vision` row that covers every shelf photo, the gate takes its accuracy, invented-title, automatic-add and refusal measures from that row's shelf slice and from the combined row's single slice. The table names the pair.
  - Speed and thermals stay on the phone's combined row: the phone's rows show first, and the eval does not time the server's read.
  - With no `server_vision` row (no reader set up), the gate is the combined row's, as ADR-032 left it.
  - The regression check judges `server_vision`. `server_model` stays a diagnosis row.
  - The bars in docs/02 are unchanged.
- **Alternatives:**
  - Keep judging the phone's combined row: rejected. It is not what the owner sees on a shelf when the reader answers.
  - Judge both and fail on either: rejected for the verdict, because the phone's shelf rows are a fallback now. They stay in the report, and the regression check still judges them, so a change that makes the fallback worse is still caught.
  - Add a bar for the server's read time: not now. The eval reuses kept readings and has no timing for it; the scanner's own log has (#832).
- **Consequences:**
  - Gate results before and after this change aren't comparable. The baseline of 2026-11-28 (#855) already carries the server rows.
  - On the build-175 run the verdict is still `fail`: book spine top-3 is 93.47% against 95%, and one of two loose cartridges is wrong.
  - A host with no reader is judged on the phone's rows alone, which on iOS 27.3 are well under the book spine bar.
  - The whole-shelf speed bar (8 s) now describes the phone's rows only. The server's read arrives later (ADR-033 measured 6 to 11 seconds on average on the PC and up to 23 on the fullest shelf, longer after the reader has slept), and nothing in the gate judges that.

## ADR-035: A shelf row ends the same whenever its answer arrives, and the phone's rows beside the server's read are guarded

- **Status:** **Accepted** (2026-11-29; written by the lead). No new owner decision: it makes ADR-034's claim true on a real phone and bounds the phone rows that stand beside the server's read. Built in #880, #886, #887 and #888.
- **Context:**
  - The owner's first walk of the one-at-a-time Review on a real shelf (TestFlight build 175) went badly: 16 VHS tapes, and Review walked 33 rows where the rule the eval scores (`server_vision`) gives about 17 for the same answers (#871).
  - ADR-034 says the gate measures "the shelf rows the app shows". On a real phone it did not. The eval scores finished answers and has no state for "still pending when the server answered". On that snap identify left 25 of 28 phone rows `Pending` (its 2-second budget), the resolve job answered them over the next 90 seconds, and 13 were still `Pending` when the server's read arrived. The settle never touches a `Pending` row, and nothing settled the snap again, so the server's row and the phone's rows for one tape all stood.
  - The phone rows that did stand beside the server's read were also wrong: a studio banner read as a title, an author's name searched as a title, a book record of a video letting every book-first row stand, "+1 10 56" counted as a three-word title (#877).
  - The phone split the photo into 24 text pieces for 16 tapes: a logo and its title as two pieces, one tape read twice, sliver boxes, and one box 0.92 of the photo wide. A wide box stopped the server's cards from borrowing the spines' boxes (#884).
  - The server's rows arrived 84 seconds after the shutter, though the read took 7. The phone's request dropped 6 seconds into the read, the read was cancelled about a second from done, and the app retried after its 30-second wait (#873).
- **Decision:**
  - **One rule: a row ends the same whether its answer came inside identify's budget or from the resolve job.** When the job answers a phone row of a snap, it runs what identify would have run on that answer (the kind, place and repeat passes against the snap's other rows as they are now). When the snap's server read has already arrived, it then settles the snap again with the same rule that `:read-shelf` uses (the code is shared). Nothing a person acted on changes, and every phone row the late settle keeps gets a `shelf_settle` trace step saying why it stands.
  - **A server read that a phone row stands in for is kept, as a repeat-skipped server row ("folded").** The app already treats a repeat-skipped row as no card, listed under Skipped as "Read twice", so this needs no schema change and no contract change. If the stand-in later loses its place, the folded read comes back as the card, with that row's box and segment. Folded rows stay out of the session's counters. Dropping the server's read instead would lose it when the stand-in later goes.
  - **Five guardrails on the phone's Vision rows that stand beside the server's read** (`PcShelfUpgrade.Decide`, before the copies rule; copies and server reads are untouched):
    - the row's family must be a leading family on the photo (the one with the most server reads; ties all count);
    - a title whose words are all banner words (a word of 3 or more letters on 3 or more spines) does not stand;
    - a row that is a server read's creator name does not stand;
    - a row whose release is part of a server read's release (or a longer one whose extra words are in neither the read nor its lines) does not stand;
    - numbers and roman numerals are not title words.
    Sized offline on the eval, the five remove 11 rows, none of them right. Measured on the PC after the merge, the `server_vision` shelf row shows 325 right of 364 (was 325 of 375), books 233 of 245.
  - **The phone merges a spine's own pieces** (`guardPieces`, #886; after the shelf split, never on covers). Pieces in one band whose title boxes overlap by at least 0.35 of the narrower, or whose title centres are closer than half the median pitch, become one, while the merged width stays within 1.5 times the median. A leftover piece wider than 2.5 times the median (or half the frame) is split again by its tall lines when that gives two columns; otherwise it goes out with no box: it keeps its card, lights nothing, and no longer stops a server card from borrowing a spine's box.
  - **A shelf read the reader has started is finished and kept when the phone's request drops** (#888). The read runs in a task of its own that only the API stopping cancels; a second ask for the same snap waits for it and is answered from the stored rows, so a retry never starts a second read. The app's first retry after a dropped send is 5 seconds (then 30, 60, up to 5 minutes), and the reader is woken when the app returns to the foreground signed in, not only when the scanner opens.
- **Alternatives:**
  - Leave late rows to the eval's finished answers: rejected. That is the gap this ADR closes; a replay of the real snap now ends with the same shown titles as `EvalCombination.OfServerRead` (#880).
  - "The match shares no word with the read does not stand": rejected, measured. It loses 2 to 6 right books and fails the gate. Banner words applied to kept copies lose one right film, so copies stay out of the guardrails.
  - Merge pieces with no width cap: rejected, measured. It fuses up to 23 (whole shelves chained). A 0.3 overlap fuses two real books; 0.35 does not.
  - Drop a wide piece as a card: rejected, measured. 29 more items lose their only piece, and it places no more server reads than keeping the card without a box (124 against 125).
  - A framing hint ("move closer"): not built, because the data does not support it. Reads do not fall off with lettering size (30 to 45 px letters read 0.70 right on the phone and 0.90 on the server; 60 to 80 px, 0.89 and 0.89) or with spines per photo. What falls off is an item with no upright title line at all (0.42 on the phone, 0.73 on the server), which no guide line fixes (#884).
- **Consequences:**
  - The `server_vision` row now describes what the phone ends with after the late settle, not only what the eval computes. Review's count for a shelf should be close to the eval's, and the `shelf_settle` steps explain each late row from the database.
  - `guardPieces` was sized offline on stored pieces, which lack rectangles and line confidences (re-running the splitter reproduces 308 of 376), and one merge on the tape photo (Fievel Goes West with An American Tail) is wrong if those are two tapes. It changes the phone's own rows, so **a phone eval run on the next build confirms it**: no fewer right titles, fewer rows shown, more server reads placed on the right spine (about 93 of 344 before, about 125 expected).
  - The leading-family and banner-word rules are measured on one mixed book-and-film photo, and the part-of-a-release rule can drop a right book of a series when the server read a longer title that contains it. A dropped row is under Skipped with Put back.
  - Real items that lose their box under the wide-piece rule on the recorded photos include Congo, The Truth According to Ember, The Luckiest Lady in London and Manacled (#886 lists them). The card stays.
  - A cold reader still takes 37 to 53 seconds to load (#873). The foreground warm-up hides it only when the app is opened in time. `--sleep-idle-seconds` is unchanged; #888 suggests 900 seconds, and the compose file is the lead's.
  - Open follow-ups: #885 (a rejected stand-in holds its place against a late read; the restore can lend a box a standing row holds; two surviving mutants; server-only repeat rows show under Skipped in the app and Put back makes a second card; the un-skip gap; a request ceiling for the job path), #889 (a member removed mid-read; slow-failing tests; shutdown between save and enqueue; warm on a cold launch), #881 (a re-score replays the answers its run recorded; see docs/09), and #870 (the scan cleanup deletes a session 7 days after it was created, not after its last use; a fix is open in #875).

## ADR-036: No Apple-only model; the server's open model reads single covers too (owner decision; extends ADR-033, replaces ADR-032's choice of engine)

- **Status:** **Accepted** (owner decision, 2026-12-22; written by the lead). Built in #936, #937, #938, #939 and #944. Deleting the model's code from the app is a later step.
- **Context:**
  - The owner: for the long-run health of the app it is better not to depend on a proprietary model that runs on one manufacturer's phones. This also approves sending single-cover photos from the phone to the owner's server.
  - On shelves the Apple model's answers varied between runs, and the kinds it named sent films to books. The server-first row did not use its reads.
  - On the 19 golden single items the Apple model had 16 right after matching, the phone's text alone 7, and the server's reader 10 with the shelf prompt. With a prompt written for one item, the server's model read 18 of 19 titles exactly and 19 of 19 kinds, in 1.4 s at the median at 1024 px. Larger pictures were slower and no better.
- **Decision:**
  - The scanner and the evals do not use the Apple model. The phone keeps Apple Vision for barcodes, text, outlines and feature prints.
  - The server's reader reads single covers and loose items: one question, a 1024 px still, no second look. The picture is read in memory and never stored.
  - One pure rule picks a cover's card (docs/02). A server row never adds itself.
  - The app shows a cover as being read rather than a guess that may change, with a time limit.
- **Alternatives:**
  - Keep the Apple model for covers: rejected by the owner.
  - Show the phone's read at once and replace it: rejected. It is right on 7 of 19 covers, so the card would often change under the person's eyes.
  - Add a cover by itself when the server is sure: rejected. One model's word is not evidence enough.
- **Consequences:**
  - With the server off or busy, a cover is read from its printed text alone, which is much weaker.
  - A shelf the server cannot read also loses the few titles the Apple model used to add to the phone's own read.
  - A cover whose card is the server's own row always waits in Review. Only a phone row can still be added by itself, as before. More covers therefore need a look, and the eval's review rate for singles is expected to rise.
  - The graphics card is shared with whatever else the PC does. In the first re-score with covers, 17 of 19 cover reads timed out. Other programs were using the card right afterwards, which is the likely cause but was not recorded during the run (#945). So **the accuracy after matching is not measured yet**.
  - Apple Vision is still Apple-only. An Android app would need its own text and barcode reading.
  - Old scans and eval runs keep the engine name `apple_model`.
