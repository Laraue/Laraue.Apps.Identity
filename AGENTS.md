# AGENTS.md

Guidance for AI agents working in this repo. Human-readable conventions and gotchas that aren't
obvious from the code alone.

## What this project is

The global identity source of truth for the Laraue.* ecosystem. Every other Laraue app
(`Laraue Boards`, `Laraue Learn Language`, ...) has its own local notion of a user (today: a
Telegram id) - this service is what turns that local identity into one global Laraue user id
(`Guid`), shared across every service, and is where "which services does this user use" gets
recorded. It is intentionally **not** a billing/subscription service - that's
`Laraue.Apps.Billing`, a separate app; this service only answers "who is this user, globally" and
"what has this user touched".

**Stage 1**: internal gRPC only, one login method (Telegram id). Callers
(`Laraue.Apps.Boards` first, `Laraue.Apps.LearnLanguage` next) call
`UserIdentityService.CreateUserIfNotExists` with their local Telegram id + which service they are,
and get back the global user id, creating the global user on first sight of that Telegram account.

**Stage 2**: Google as a second login method -
`UserIdentityService.CreateUserIfNotExistsByGoogle`, same get-or-create semantics keyed by the
Google ID token's `sub` claim (`GoogleAccount` table). The **caller** verifies the Google ID token
(Boards does it with its own Google client id) and passes only the verified subject/profile here -
this service never sees the raw token and has no Google config. Signing up with Google and with
Telegram creates *different* global users.

**Stage 3**: account linking (BRD-218) - `LinkTelegramAccount`/`LinkGoogleAccount` add
the missing account to an existing global user, at most one Telegram and one Google account per
user. Business outcomes come back as a `LinkAccountResult` value (linked / moved / not moved
because its owner is used by another service / user already has another account of that kind), not as gRPC errors, so the caller
can react to each; only real errors are RPC failures (`NOT_FOUND` unknown user, `INVALID_ARGUMENT`).
An account that belongs to another global user (its current owner) is moved to the requested user
unless another service uses that owner (`IsUsedOnlyByAsync`) - so an account is never pulled away
from a user another Laraue app knows. Whether the owner has data in the *calling* service is the
caller's check, done before calling: this service can't see that data, and the contract says not to
call at all when the owner has some (there's deliberately no "move only if empty" flag - Boards, the
only caller, would always set it). The owner left behind is not deleted: if the move took their last
sign-in account, `User.MergedIntoUserId`/`MergedAt` record which user they were absorbed into (a
trail for support/analytics and for later token revocation); an owner who keeps their other account
stays a regular user.

**Stage 4 (this state)**: email/password accounts (BRD-383) - `SetPasswordAccount` creates a global user with a
`PasswordAccount` for an unknown email (profile `GivenName` = the email's local part) or replaces the password of a
known one, and `AuthenticateByPassword` checks an email/password pair. Both record the calling service as used. There's
no separate sign-up and no "reset password" flow: the **caller** decides who gets an account and what its password is
(Boards sets its app review accounts from its own config at startup, so a reviewer of an MCP directory can sign in
without Telegram or Google). This service doesn't know where an account came from. Emails are stored trimmed and
lower-cased. Passwords are 12-128 characters, stored only as an ASP.NET Core Identity `PasswordHasher` hash, and
`SetPasswordAccount` with the same password again changes nothing (callers call it on every start). An unknown email
and a wrong password both fail with the same `UNAUTHENTICATED` status and message, and an unknown email is verified
against a throwaway hash so both take about as long; each failure is logged as a warning (the email, never the
password). There is no rate limit here: it's internal gRPC, and the public endpoint in front of it (Boards) limits
attempts.

**Profile** (BRD-220): `User.UserName`/`GivenName`/`FamilyName` are the user's own profile, filled
once from the account the user is created with (Telegram username/first/last name; Google given/family
name, or its full name / email local part as `GivenName` when it has no split name) and never
overwritten by later account refreshes or links - so they can become user-editable independently of
any account. `DisplayName`/`Initials` are derived from them once, by
`UserDisplayName.From` (user name, else "Given Family", else either one, else "Unknown"), and stored, so
every caller shows the same name instead of deriving it its own way. `GetUserProfile` returns them all, so callers read the profile here
instead of keeping their own copy (Boards derives a member's name in an organization from it when
they join). A plain read - it doesn't record the calling service as used; `NOT_FOUND` for an unknown
user.
`UpdateUserProfile` (BRD-238) is the user editing it: given/family name and display name are replaced
with the values given and stored as-is (trimmed, blank names cleared) - `DisplayName` is *not* derived
again, since the derived display name puts the user name first and editing only given/family name
would change nothing visible. `Initials` aren't taken from the caller: they're derived from the new
display name (`UserDisplayName.InitialsOf` - first letters of its first two words), so they always
match it. `UserName` (a Telegram username) isn't editable. Lengths are the columns'
(`User.NameMaxLength`, `DisplayNameMaxLength`); the display name is required - an invalid value is
`INVALID_ARGUMENT`. Account profile fields (`TelegramAccount`/`GoogleAccount`) stay what the provider last reported.
`GetUserProfile`/`UpdateUserProfile` also return the linked Google account's `google_email` (BRD-223, unset
without one) - not part of the profile or editable, just read from `GoogleAccount`, so a caller can
tell apart a Google-only user, who has no user name (first consumer: the feedback service's Telegram
notifications). Other per-account data (Telegram id, language) isn't returned - add it when a caller
needs it.

**Not built yet - future stages, don't add speculatively**:
- Merging two global users that both have data (moving everything from one into the other, with
  a "merged into" redirect for services that knew the old id) - today an account can only be moved
  away from an owner no other service uses.
- Any public-facing API (a `WebApiHost`, e.g. for "see all your subscriptions/services/transactions
  in one place"). Stage 1 is internal-gRPC-only on purpose - see "Project layout".
- Aggregating actual subscriptions/transactions from `Laraue.Apps.Billing` here. This service only
  tracks *that* a user has touched a service (`UserService`), not what they've paid for - that
  stays Billing's job. A future "user dashboard" stage would likely have this service's public API
  call out to Billing's internal gRPC API to assemble that view, not duplicate Billing's data here.

## Domain model

- `User` - a global Laraue user identity (`Id` Guid, `CreatedAt`, the user's own profile - see
  "Profile" above). Carries no credential itself -
  see `TelegramAccount` below for how a user actually authenticates. Keeping credentials in their
  own table(s) rather than on `User` is what let a second login method (`GoogleAccount`, stage 2)
  be added without touching `User` or anything downstream of it.
- `TelegramAccount` - links a Telegram account to a `User`. `TelegramId` (the Telegram-assigned
  numeric id, **not** database-generated - see the `ValueGeneratedNever()` note in
  `DatabaseContext`) is the actual lookup key: it's globally unique per Telegram account, not per
  calling service, so the same Telegram account always resolves to the same global `User`
  regardless of which service asks (`Laraue Boards` and `Learn Language` calling with the same
  `TelegramId` get the same global user id back). Also carries the Telegram profile fields
  (`TelegramUserName`/`TelegramFirstName`/`TelegramLastName`/`TelegramLanguageCode`) - these
  intentionally mirror `Laraue.Telegram.NET.Authentication.Models.ITelegramUser`'s field
  names/lengths (see that package's `ITelegramUser.cs`) for consistency with how the other Laraue
  apps model a Telegram user, even though this entity doesn't implement that interface itself (its
  "system id" concept is the separate `UserId` FK, not its own PK, so the interface's `Id`/`TKey`
  shape doesn't map cleanly onto it). One exception: `TelegramLanguageCode` is 35, not 2 - Telegram
  sends an IETF tag (`pt-br`), which didn't fit and broke sign-up (BRD-332). All optional, and refreshed on *every*
  `CreateUserIfNotExists` call, not just when the row is first created - Telegram profiles change
  (username, display name) and this is meant to stay current, not just capture a first snapshot.
- `GoogleAccount` - the Google counterpart of `TelegramAccount`. Keyed by `GoogleSubject` (the ID
  token's `sub` claim - stable and never reused, unlike `Email`, which the account owner can
  change). Profile fields (`Email`/`Name`/`GivenName`/`FamilyName`) use the ID token's standard
  claim names and are refreshed on every call, same as `TelegramAccount`'s.
- `PasswordAccount` - an email/password sign-in (BRD-383), keyed by `Email` (lower-cased), with `PasswordHash`,
  `CreatedAt` and `PasswordChangedAt` (moves only when `SetPasswordAccount` gets a different password). At most one
  per user, like the other two.
- At most one `TelegramAccount` and one `GoogleAccount` per user: `User.TelegramAccount`/
  `User.GoogleAccount` are one-to-one navigations, backed by unique indexes on each table's `user_id`
  (BRD-223). Account linking checks this itself and returns "already has another account", so the
  index only matters for a concurrent link, which now fails instead of leaving the user with two
  accounts of one kind.
- `Service` - a consuming app (`LaraueBoards`, `LearnLanguage`), identified by its own `ServiceId`
  enum. This is a deliberately independent registry from `Laraue.Apps.Billing`'s own `ServiceId`
  enum - the two services aren't schema-coupled, even though the numeric values happen to start the
  same way today. Don't assume a given id means the same service in both systems.
- `UserService` - records that a `User` has used a `Service` (composite key
  `UserId`/`ServiceId`, `FirstSeenAt`). One row per user per service no matter how many times
  `CreateUserIfNotExists` is called for that pair - this is the basis for "which services does this
  user already use" from the top-level vision for this app.
  `Source` (BRD-295) is where the user came to that service from - a landing link's `ref`/`utm_source`, a bot
  `/start` parameter, a Mini App `start_param` - and is stored only by the call that creates the row (a later
  call's is ignored), so each service keeps its own first source for a user. Callers send what they saw, raw:
  `source` (their own explicit one, e.g. a bot parameter or Boards' invite rule), `landing_url` (the first page the
  user opened) and `referrer`. `SignUpSource.Resolve` - the one place these rules live - picks the explicit source,
  else the landing link's `ref`, else its `utm_source`, else the referring site (known ones by short name, search
  engines by name - both lists in `SignUpSources` of InternalApiHost's `appsettings.json` (`SignUpSourceOptions`), so a
  new launch site is a config change; any other site by host; the same site counts as none), then normalizes it (lower-case, `a-z 0-9 . - _`,
  64). `ReferrerHost` keeps the referring site's host (never the URL) next to it, to see what's behind a source. Both create calls return the stored
  value (`CreateUserIfNotExistsResponse.source`: this call's, or the earlier call's that created the row), and a
  caller keeping its own copy stores that instead of normalizing its own. Sign-ups per source and service are
  `identity_service_users_by_sign_up_source` (see "Metrics"); a funnel by source needs the service's own data, so a
  service keeps its copy for that (Boards' `boards_funnel_users_by_source`).

## Project layout

Solution: `Laraue.Apps.Identity.sln`. Structured the same way as `Laraue.Apps.Billing` (see that
repo's `AGENTS.md` if you need the fuller rationale for this layering) - `Host -> Host{Services} ->
Services`, with a host never referencing `Services` (or `DataAccess`... though see the
InternalApiHost note below) directly, only through its own `Host{Services}` project.

- `src/Laraue.Apps.Identity.DataAccess` - EF Core `DatabaseContext`, entities, migrations, and the
  static seed data (`Data/ServicesData.cs`).
- `src/Laraue.Apps.Identity.Internal.Contracts` - the `.proto` service-to-service contract
  (`Protos/user_identity.proto`, `UserIdentityService.CreateUserIfNotExists`/`CreateUserIfNotExistsByGoogle`/`LinkTelegramAccount`/`LinkGoogleAccount`/`GetUserProfile`/`UpdateUserProfile`/`SetPasswordAccount`/`AuthenticateByPassword`) plus its generated
  stubs, built with `GrpcServices="Both"` so it ships both the client stub (for callers like
  `Laraue.Apps.Boards`) and the server base class from one package. `IsPackable=true` - published to
  NuGet.org as `Laraue.Apps.Identity.Internal.Contracts` via `.github/workflows/nuget-publish.yml`
  (manual `workflow_dispatch` trigger; on `main` publishes the base `<Version>` from
  `Directory.Build.props` as-is, on any other branch appends `-alpha.<run number>` - same mechanism
  as Billing's, see that repo's `AGENTS.md` "NuGet publishing" section for the full explanation).
  No DB/ASP.NET dependencies - kept minimal so it can be shared as a package.
- `src/Laraue.Apps.Identity.Services` - core business logic (`UserIdentityService` -
  `CreateUserIfNotExistsAsync`), not tied to gRPC or any other host. Validates the `ServiceId` and
  handles the actual "look up by TelegramId, create the User + TelegramAccount if new, then ensure
  the UserService row exists" flow, including retrying past a lost race on either insert (see the
  `DbUpdateException` catches in `UserIdentityService.cs` - two concurrent `CreateUserIfNotExists`
  calls for the *same* Telegram account, or the same user+service pair, are expected and handled,
  not a bug).
- `src/Laraue.Apps.Identity.InternalApiServices` - the gRPC-facing implementation of
  `Internal.Contracts` (`UserIdentityGrpcService`, mapping wire types <-> `Services` types) plus its
  own DI composition (`ServiceCollectionExtensions.AddInternalApiServices()` registers
  `IUserIdentityService`/`UserIdentityService`). Kept out of `InternalApiHost` on purpose, same as
  Billing's `InternalApiServices`/`InternalApiHost` split.
- `src/Laraue.Apps.Identity.InternalApiHost` - the gRPC host: `Program.cs` only (Kestrel h2c/DI/
  OpenTelemetry wiring, migrations on startup via `db.Database.MigrateAsync()`). No gRPC service
  implementations of its own. Listens on **two separate ports** (`Kestrel:GrpcPort`/`:HealthPort` in
  config, 5363/5364 by default) - one HTTP/2-only for gRPC, one HTTP/1.1-only for `/_health`/
  `/_metrics`. This isn't a stylistic choice: Kestrel cannot multiplex HTTP/1.1 and cleartext HTTP/2
  (h2c) on the *same* endpoint without TLS (no ALPN to pick per-connection) - a single endpoint
  declared `HttpProtocols.Http1AndHttp2` over plaintext silently downgrades to HTTP/1.1-only, which
  breaks every gRPC call with a client-side `HTTP_1_1_REQUIRED` error. Caught by actually running
  the host and calling it over a real socket - `WebApplicationFactory`'s in-memory `TestServer`
  (used by the integration tests below) bypasses Kestrel's real listen config entirely, so it never
  exercises this and won't catch a regression here. If you ever "simplify" this back to one shared
  `Http1AndHttp2` endpoint, you will silently reintroduce this bug - don't, even though (per Billing's
  `Program.cs`, which this was originally copied from) it looks like it should work.
  Health stays a plain REST `/_health` endpoint (not the gRPC Health Checking Protocol) - `/_metrics`
  (Prometheus scraping, plain HTTP GET, no gRPC support) needs this second port regardless, so
  there's no port saved by moving health onto the gRPC port, and REST keeps this consistent with
  Billing/Boards' `curl`-based Docker healthchecks. (This was tried the gRPC-native way first and
  reverted for exactly this reason - don't re-introduce it without also finding a way to drop the
  Prometheus port.)
- `tests/Laraue.Apps.Identity.IntegrationTests` - `InternalApiTestHost` wraps
  `WebApplicationFactory<Program>` for `InternalApiHost` and hands back a real generated
  `UserIdentityService.UserIdentityServiceClient` wired to the in-memory `TestServer` via
  `Grpc.Net.Client` (no real socket) - tests call the gRPC contract the same way another Laraue app
  would, not the business-logic interface directly. Same per-test pattern as Boards: every test
  starts with `using var testScope = host.CreateTestScope();` - `InternalApiTestHostScope`'s
  constructor calls `DbExtensions.CleanDatabase` (wipes `UserServices`/`TelegramAccounts`/
  `GoogleAccounts`/`PasswordAccounts`/`Users`, not the seeded `Services` table), and `testScope.Database` is the
  (no-tracking) `DatabaseContext` for direct assertions. Test classes are marked
  `[Collection("IntegrationTest")]` so they never run in parallel against the shared test database.

## Metrics

Prometheus metrics on `InternalApiHost`'s `/_metrics` (health port), `System.Diagnostics.Metrics`, meter
`Laraue.Apps.Identity` (BRD-274). Same conventions as Billing's "Metrics" section.

- **Naming**: dotted `identity.<noun>.<verb or state>`; the exporter makes counters `identity_<noun>_<verb>_total`.
  A new counter goes into `IdentityMetrics` (`Services/Metrics`) with a typed `Record...` method.
- **Counters are events**, recorded after the row is saved (a lost insert race records nothing):
  `identity_users_registered_total{method,service}` (method telegram|google|password, service = the caller the user signed up
  from), `identity_service_users_added_total{service}` (a user's first call from a service, new or existing user),
  `identity_accounts_linked_total{provider,outcome}`.
- **Gauges are state**, read from the database so they survive a restart (`IdentityStateMetrics` in
  `InternalApiServices`, refreshed every 30 s): `identity_users` (total, absorbed users excluded),
  `identity_users_by_source{source}` (telegram only | google only | both - the accounts, not the sign-up source; a password-only user is in `identity_users` but in none of these),
  `identity_service_users{service}` (a user of several services counts in each),
  `identity_service_users_by_sign_up_source{service, source}` (`UserService.Source`: each service's
  `MaxSignUpSourcesPerService` most common sources, `other` for the rest, `none` without one - sources are free values,
  so the label is capped per service rather than listed). Plot them over time for growth; with replicas use `max()`.
- **Labels are low-cardinality**: method, provider, service, source, outcome. Never a user or account id.
- **Tests** scrape `/_metrics` (`IdentityMetricsTests`); the test host turns the exporter's scrape cache off.

## EF Core

- Snake_case naming convention (`.UseSnakeCaseNamingConvention()` in `InternalApiHost/Program.cs`),
  same as Billing.
- `TelegramAccount.TelegramId` is the entity's primary key **and** an externally-supplied value (the
  Telegram-assigned id), not a database identity/sequence - `DatabaseContext.OnModelCreating` calls
  `.Property(x => x.TelegramId).ValueGeneratedNever()` on it. Without this EF defaults a `long`
  primary key to an identity column, which would silently ignore whatever `TelegramId` the caller
  actually sent. If you add another external-id-as-primary-key table later (e.g. a Google account
  id), it needs the same treatment.
- Timestamps are UTC `DateTime` (not `DateTimeOffset`), taken from `IDateTimeProvider`
  (`Laraue.Core.DateTime`, registered in `AddInternalApiServices()`) rather than `DateTime.UtcNow`,
  same as Boards. Npgsql stores them as `timestamp with time zone` - the same column type a
  `DateTimeOffset` maps to, which is why switching the CLR type needed no schema change.
- Reference data (`Service`) is seeded via EF Core `HasData` in `DatabaseContext.OnModelCreating`,
  sourced from `DataAccess/Data/ServicesData.cs` - adding a new consuming service means editing that
  file and adding a migration, same convention as Billing's `*Data.cs` classes.

## Database safety

Same rules as `Laraue.Apps.Billing`: migrations run automatically on startup
(`InternalApiHost`/the integration test host both call `MigrateAsync()`/`Migrate()`), there's
normally no need for `dotnet ef database update` by hand, and **never run `dotnet ef database
drop`** - `--startup-project` determines which `appsettings.json` connection string a command
targets, and it doesn't necessarily point at the test database (dev `identity` vs. test
`identity_tests`). Confirm which database a destructive command targets before running it, and ask
first if there's any ambiguity.

## Deploy

`.github/workflows/dotnet.yml`'s `deploy` job packs `InternalApiHost`'s publish output, scp's it to
`/home/laraue/identity-internal-api-host` on the deploy server, then runs `docker compose build
identity-internal-api-host` / `docker compose up -d --force-recreate identity-internal-api-host` there -
same shape as Billing/Boards' `deploy` jobs (see those repos' `dotnet.yml` if you need the fuller
pattern), runs only on push to `main`, one matrix entry.

This was the **first** deploy pipeline for an `InternalApiHost`-shaped (gRPC-only) service in the
Laraue ecosystem - Billing's own `InternalApiHost` has no deploy job anywhere, so there was no
existing convention to copy; this one was designed from scratch, following the `WebApiHost` deploy
shape as closely as it still made sense to. If you add a deploy job for another gRPC-only host
later, this is the pattern to copy instead of Billing's (nonexistent) one.

**Prerequisites this repo's CI does *not* set up itself** (all on the GitHub repo, done once, by a
human, not by this workflow):
- A `docker-compose.yml` service block named `identity-internal-api-host` on the deploy server itself,
  with a build context at `/home/laraue/identity-internal-api-host` (where CI uploads the published
  binaries) - this repo doesn't own or contain that file.
- A GitHub Environment named `internalapi-production` (Settings -> Environments) - the job's
  `environment: ${{ matrix.environment }}` targets it, same as Billing/Boards' `webapi-production`
  etc.
- Repo (or environment-scoped) secrets: `SSH_HOST`, `SSH_PORT`, `SSH_USER`, `SSH_PASSWORD`,
  `TELEGRAM_BOT_TOKEN`, `TELEGRAM_CHAT_ID`. This is a separate GitHub repo from Billing/Boards, so
  these secrets don't carry over automatically even if the values happen to be the same.

## Testing

Naming convention: `{Handler}_Should{ExpectedBehavior}_When{Condition}`, matching Billing/Boards.
Prefer a separate `[Fact]`/`[Theory]` per case over one test covering several scenarios.

## Task flow

Create branch with pattern `feature/task-number-task-description`, matching Billing/Boards'
convention.
