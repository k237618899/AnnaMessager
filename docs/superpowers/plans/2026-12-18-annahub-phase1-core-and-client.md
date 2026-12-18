# AnnaHub Phase 1 (Core Hub + QQ/Teams + Scheme A Client) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Build the standalone C# `AnnaHub` multi-IM gateway backed by PostgreSQL 19 (including the `/setup` Web Admin Dashboard with Passkey support and built-in QQ + Teams adapters) and integrate `AnnaHubBackend` + Scheme A unified inbox UI into `AnnaMessagerNext` for Windows Desktop, Lumia 950 XL (WP10M), and Sharp SH-02L (Android flip phone).

**Architecture:** `AnnaHub` (`C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub`) runs as a .NET 10 ASP.NET Core server paired with `postgres:19-alpine` (`Npgsql`, `JSONB` segments, `pg_trgm` fuzzy search), exposing a single multiplexed WebSocket (`/ws`) and HTTP media/FFmpeg proxy (`/media`) using Satori-inspired `AnnaHub v1` contracts (`netstandard1.4` DTOs synced cleanly to `Anna.Core`). `AnnaMessagerNext` adds `BackendProtocol.AnnaHub = 2` and a compact Platform Filter strip (`All | QQ | Teams | WA | Line`) over a fixed tab bar while keeping legacy direct OneBot11/Milky modes intact.

**Tech Stack:** C# / .NET 10 (`net10.0` server & tests, `netstandard1.4` / C# 7.3 contracts & `Anna.Core`), ASP.NET Core Minimal API + `System.Net.WebSockets`, PostgreSQL 19 (`Npgsql`), `Fido2NetLib` (WebAuthn/Passkey), `xUnit`, VS 2017 MSBuild 15.0 (UWP ARM/x64), `.NET 10 Android`.

**Spec:** [2026-12-18-annahub-multi-im-design.md](../specs/2026-12-18-annahub-multi-im-design.md)

## Global Constraints

- `AnnaHub.Contracts` and `Anna.Core` MUST stay `netstandard1.4` + `LangVersion 7.3` compatible for VS 2017 UWP 15063 ARM/x64 `.NET Native` builds.
- Single active account per platform (`qq`, `teams`, `whatsapp`, `line`); every `chat_key` MUST use `<platform>:<native_chat_id>`.
- Client connects to `AnnaHub` over **1 persistent WebSocket** (`/ws`) and **HTTP media proxy** (`/media/{id}`); default `chats.list` limit = `30`, `messages.history` limit = `20`.
- Storage MUST use **PostgreSQL 19** (`postgres:19-alpine`, `Npgsql`, `JSONB` segments, `pg_trgm` fuzzy search, AES-GCM encrypted adapter credentials).
- `/setup` Web Admin Dashboard MUST enforce `ADMIN_ALLOW_LAN_ONLY=true` by default and require Admin Password or WebAuthn/Passkey auth with signed `HttpOnly` cookies.
- Preserve existing direct `BackendProtocol.OneBot11` and `BackendProtocol.Milky` modes without breaking regression tests.

## Review Focus

- **Async Echo Dedup Latency**: Teams Power Automate Flow 2 can take 1–3+ minutes to echo back a sent message with a new Graph ID; `client_msg_id` and recent self-text fallback MUST merge/deduplicate without creating duplicate bubbles (Task 3, Task 6).
- **Redirect-Aware Media Proxy URLs**: Clients connecting via `wss://hub.example.com` (with STUN 307 redirect to `http://host:port`) MUST resolve relative `/media/{id}` URLs against the post-redirect HTTP origin and attach `token` cleanly (Task 4, Task 6).
- **Web Admin Security Bypass**: Spoofed `X-Forwarded-For` headers from WAN requests MUST NOT bypass `ADMIN_ALLOW_LAN_ONLY=true`, and Passkey registration/assertion MUST gracefully guard non-HTTPS non-localhost origins (Task 5).
- **Pinned + Timestamp Cursor Stability**: PostgreSQL `chats.list` cursor pagination across `is_pinned DESC, last_message_time DESC, chat_key ASC` MUST never skip or duplicate chats when timestamps tie or pin state flips (Task 2).
- **SH-02L Tab & Filter D-Pad Ergonomics**: 3.4" flip phone MUST keep exactly 4 top tabs (`1.Chat`, `2.Frd`, `3.Grp`, `4.Set`) and allow D-Pad / `*` key cycling of active platforms without stealing focus from the list (Task 9).

---

### Task 1: Initialize `AnnaHub` Repository, `AnnaHub.Contracts`, and Docker Compose

**Files:**
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\AnnaHub.sln`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Contracts\AnnaHub.Contracts.csproj`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Contracts\HubProtocolModels.cs`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Core\AnnaHub.Core.csproj`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Server\AnnaHub.Server.csproj`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\tests\AnnaHub.Tests\AnnaHub.Tests.csproj`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\docker-compose.yml`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\src\Anna.Core\Backends\AnnaHub\AnnaHubContracts.cs`

**Interfaces:**
- Produces in `AnnaHub.Contracts` (namespace `AnnaHub.Contracts`):
  - `HubPlatforms` (`Qq`, `Teams`, `WhatsApp`, `Line`, `All`)
  - `HubRequest { string Id; string Op; JObject Params; }`
  - `HubResponse { string Id; bool Ok; JToken Data; string Error; }`
  - `HubEvent { string Event; string Platform; JToken Data; }`
  - `HubPlatformInfo`, `HubCapabilities`, `HubChatDto`, `HubMessageDto`, `HubSegmentDto`, `HubContactDto`, `HubGroupDto`, `HubPageResult<T>`
  - `AdapterRegisterPayload`, `AdapterEventPayload`, `AdapterCallRequest`

- [ ] **Step 1: Initialize git repo and project skeletons under `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub`**

Create `AnnaHub.sln`, `AnnaHub.Contracts` (`netstandard1.4`, `LangVersion 7.3`, `Newtonsoft.Json 13.0.3`), `AnnaHub.Core` (`net10.0`), `AnnaHub.Server` (`net10.0`, ASP.NET Core), and `AnnaHub.Tests` (`net10.0`, `xunit`), plus `docker-compose.yml` defining `postgres:19-alpine` (healthcheck `pg_isready`, named volume `pgdata`) and `annahub` service.

- [ ] **Step 2: Define `HubProtocolModels.cs` and write serialization contract test**

```csharp
[Fact]
public void HubRequest_And_HubChatDto_Serialize_WithExpectedSnakeCaseFields()
{
    var req = new HubRequest { Id = "r1", Op = "chats.list", Params = new JObject { ["platform"] = "all", ["limit"] = 30 } };
    var json = JsonConvert.SerializeObject(req);
    Assert.Contains("\"op\":\"chats.list\"", json);
    var chat = new HubChatDto { ChatKey = "teams:19:abc", Platform = "teams", Title = "Kane", DisplayInitial = "K", UnreadCount = 2 };
    Assert.Contains("\"chat_key\":\"teams:19:abc\"", JsonConvert.SerializeObject(chat));
}
```

- [ ] **Step 3: Sync `HubProtocolModels.cs` into `AnnaMessagerNext\src\Anna.Core\Backends\AnnaHub\AnnaHubContracts.cs`**

Keep a header comment noting source-of-truth in `AnnaHub` and verify `Anna.Core` builds cleanly for both `netstandard1.4` and `net10.0`.

- [ ] **Step 4: Run solution tests and contract builds**

Run: `dotnet test C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\AnnaHub.sln` and `dotnet build src\Anna.Core\Anna.Core.csproj -c Release`
Expected: `Passed! Failed: 0`, `Build succeeded.`

- [ ] **Step 5: Commit in both repos**

Commit `AnnaHub` initial scaffold and `AnnaMessagerNext` `AnnaHubContracts.cs`.

---

### Task 2: PostgreSQL 19 Schema, Migrations, Cursor Paging, and Encrypted Adapter Config Store

**Files:**
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Core\Storage\HubSchemaInitializer.cs`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Core\Storage\SecretBox.cs`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Core\Storage\IHubRepository.cs`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Core\Storage\PgHubRepository.cs`
- Test: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\tests\AnnaHub.Tests\StorageAndCursorTests.cs`

**Interfaces:**
- Consumes: `AnnaHub.Contracts` DTOs
- Produces:
  - `SecretBox(byte[] masterKey)` -> `string Encrypt(string plaintext)`, `string Decrypt(string cipherText)` (AES-256-GCM)
  - `IHubRepository`:
    - `Task InitializeAsync(CancellationToken ct)`
    - `Task UpsertChatAsync(HubChatDto chat, CancellationToken ct)`
    - `Task<HubPageResult<HubChatDto>> ListChatsAsync(string platform, bool unreadOnly, string query, string cursor, int limit, CancellationToken ct)`
    - `Task<bool> SetChatFlagsAsync(string chatKey, bool? isPinned, bool? isMuted, CancellationToken ct)`
    - `Task MarkChatReadAsync(string chatKey, string lastMessageId, CancellationToken ct)`
    - `Task<UpsertMessageOutcome> UpsertMessageAsync(HubMessageDto msg, string? clientMsgId, CancellationToken ct)`
    - `Task<HubPageResult<HubMessageDto>> ListMessagesAsync(string chatKey, string cursor, int limit, CancellationToken ct)`
    - `Task<IReadOnlyList<HubMessageDto>> SearchMessagesAsync(string platform, string query, int limit, CancellationToken ct)`
    - `Task SaveAdapterConfigAsync(AdapterConfigRecord record, CancellationToken ct)` / `GetAdapterConfigsAsync` / `DeleteAdapterConfigAsync`
    - `Task SaveAdminCredentialAsync(...)` / Passkey credential CRUD

- [ ] **Step 1: Write unit & integration tests (covering Review Focus #4 cursor tie-breaking, AES-GCM roundtrip, and `pg_trgm` SQL builder)**

```csharp
[Fact]
public void ChatCursor_EncodesAndDecodes_PinnedTimestampAndKey_Losslessly()
{
    var cursor = PgHubRepository.EncodeChatCursor(isPinned: true, lastMsgMs: 1797500000123, chatKey: "wa:123@s.whatsapp.net");
    Assert.True(PgHubRepository.TryDecodeChatCursor(cursor, out var pinned, out var tsMs, out var key));
    Assert.True(pinned);
    Assert.Equal(1797500000123, tsMs);
    Assert.Equal("wa:123@s.whatsapp.net", key);
}
```
Include integration tests guarded by `ANNAHUB_TEST_PG` env var exercising live PostgreSQL 19 (pinned-first + tie-timestamp keyset paging, `JSONB` segment roundtrip, `pg_trgm` search).

- [ ] **Step 2: Run tests to verify failure before implementation**

Run: `dotnet test tests\AnnaHub.Tests\AnnaHub.Tests.csproj --filter StorageAndCursorTests`
Expected: FAIL (`PgHubRepository` / `SecretBox` missing)

- [ ] **Step 3: Implement `SecretBox`, `HubSchemaInitializer` (`CREATE EXTENSION IF NOT EXISTS pg_trgm`, `hub_chats`, `hub_messages` with `segments JSONB` + GIN `gin_trgm_ops` index on `preview_text`, `hub_adapters`, `hub_admin_auth`, `hub_passkeys`), and `PgHubRepository`**

Ensure cursor query enforces `(is_pinned, last_message_ms, chat_key) < (@p, @ts, @k)` with `ORDER BY is_pinned DESC, last_message_ms DESC, chat_key DESC` so pagination never skips or duplicates rows.

- [ ] **Step 4: Run tests (and Docker PostgreSQL 19 test if available)**

Run: `dotnet test tests\AnnaHub.Tests\AnnaHub.Tests.csproj --filter StorageAndCursorTests`
Expected: PASS

- [ ] **Step 5: Commit**

Commit storage layer and tests in `AnnaHub`.

---

### Task 3: Hub Aggregator Router, `client_msg_id` Echo Dedup, and WS Handlers (`/ws` & `/internal/adapter`)

**Files:**
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Core\Hub\IPlatformAdapter.cs`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Core\Hub\HubRouterService.cs`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Core\Hub\SidecarAdapterHost.cs`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Server\Endpoints\HubWebSocketMiddleware.cs`
- Test: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\tests\AnnaHub.Tests\HubRouterDedupTests.cs`

**Interfaces:**
- Consumes: `IHubRepository`
- Produces:
  - `IPlatformAdapter`: `Platform`, `Capabilities`, `Task StartAsync(...)`, `Task StopAsync(...)`, `Task<HubSendResult> SendMessageAsync(...)`, `Task<HubPageResult<HubMessageDto>> FetchHistoryAsync(...)`, `Task<HubMediaPayload> FetchMediaAsync(...)`, `event EventHandler<HubAdapterEvent> EventReceived`
  - `HubRouterService`: `HandleClientRpcAsync(HubRequest req, CancellationToken ct)` + broadcasts `HubEvent` to subscribed `/ws` clients.

- [ ] **Step 1: Write failing tests for RPC routing & delayed `client_msg_id` / self-echo dedup (Review Focus #1)**

```csharp
[Fact]
public async Task DelayedSelfEcho_Within10Minutes_UpdatesOptimisticMessageInPlace_InsteadOfDuplicating()
{
    var sent = await router.HandleClientRpcAsync(new HubRequest { Id = "1", Op = "messages.send", Params = /* chat_key="teams:19:c1", client_msg_id="cli-9", text="不是兄弟" */ }, CancellationToken.None);
    Assert.True(sent.Ok);
    await router.HandleAdapterEventAsync("teams", new HubMessageDto { ChatKey = "teams:19:c1", MessageId = "graph-881", IsFromSelf = true, PreviewText = "不是兄弟", TimestampMs = sentTs + 120_000 });
    var history = await router.HandleClientRpcAsync(new HubRequest { Id = "2", Op = "messages.history", Params = /* chat_key="teams:19:c1" */ }, CancellationToken.None);
    Assert.Single(historyMsgs);
    Assert.Equal("cli-9", historyMsgs[0].ClientMsgId);
}
```

- [ ] **Step 2: Run test to verify failure**

Run: `dotnet test tests\AnnaHub.Tests\AnnaHub.Tests.csproj --filter HubRouterDedupTests`
Expected: FAIL

- [ ] **Step 3: Implement `HubRouterService`, `SidecarAdapterHost`, and `/ws` + `/internal/adapter` WebSocket middleware**

Track pending outgoing sends by `(chat_key, normalized_text, timestamp_ms)` for 600 seconds so delayed platform echoes (Teams Power Automate, etc.) update the stored `message_id` and emit a clean `message.created` with matching `client_msg_id` without duplicate entries.

- [ ] **Step 4: Run test to verify pass**

Run: `dotnet test tests\AnnaHub.Tests\AnnaHub.Tests.csproj --filter HubRouterDedupTests`
Expected: PASS

- [ ] **Step 5: Commit**

---

### Task 4: Built-in `OneBot11Adapter` (QQ), `TeamsAdapter` (C#), and `/media` Proxy + FFmpeg Transcoder

**Files:**
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Core\Adapters\OneBot11\OneBot11HubAdapter.cs`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Core\Adapters\Teams\TeamsHubAdapter.cs`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Core\Media\MediaProxyService.cs`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Server\Endpoints\MediaEndpoints.cs`
- Test: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\tests\AnnaHub.Tests\TeamsAndMediaTests.cs`

**Interfaces:**
- Consumes: `IPlatformAdapter`, `HubSegmentDto`
- Produces:
  - `GET /media/{mediaId}?thumb=1&w=256&transcode=mp4&token=...`
  - `POST /media/upload` -> `{"media_id":"...","url":"/media/..."}`
  - `TeamsHubAdapter` supporting UTF-8 BOM stripping, `1:1 chat_id` common-GUID self-AAD detection, `<emoji>`/`<img>` text extraction, QQ face emoji table, and `graphBody` (`hostedContents`) outbox writes.

- [ ] **Step 1: Write failing tests for Teams 1:1 self-AAD detection, BOM JSON decode, QQ face -> emoji + `hostedContents`, and media ID token validation**

Verify BOM-prefixed `chats.json`, 1:1 `chatId` intersection picking `selfAadId`, and `BuildGraphBody` producing `hostedContents` for PNG/JPEG bytes.

- [ ] **Step 2: Run test to verify failure**

Run: `dotnet test tests\AnnaHub.Tests\AnnaHub.Tests.csproj --filter TeamsAndMediaTests`
Expected: FAIL

- [ ] **Step 3: Implement `OneBot11HubAdapter`, `TeamsHubAdapter`, `MediaProxyService` (with disk cache + ImageSharp/Skia or FFmpeg thumbnail/H.264 MP4 transcode), and `MediaEndpoints`**

- [ ] **Step 4: Run test to verify pass**

Run: `dotnet test tests\AnnaHub.Tests\AnnaHub.Tests.csproj --filter TeamsAndMediaTests`
Expected: PASS

- [ ] **Step 5: Commit**

---

### Task 5: `/setup` Web Admin Dashboard (LAN Guard, Password Auth, Passkey/WebAuthn, Adapter CRUD & QR Pairing)

**Files:**
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Server\Security\AdminLanFilter.cs`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Server\Security\AdminAuthService.cs`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Server\Endpoints\AdminEndpoints.cs`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Server\wwwroot\setup\index.html`
- Modify: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\src\AnnaHub.Server\Program.cs`
- Test: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\tests\AnnaHub.Tests\AdminSecurityTests.cs`

**Interfaces:**
- Produces HTTP API under `/setup/api/*`:
  - `POST /setup/api/login` (Admin password PBKDF2 verify -> signed `HttpOnly` session cookie)
  - `POST /setup/api/passkey/register-options`, `/register`, `/login-options`, `/login` (WebAuthn via `Fido2NetLib`)
  - `GET/PUT/DELETE /setup/api/adapters/{platform}`, `POST /setup/api/adapters/{platform}/reconnect`, `GET /setup/api/qr/{platform}`

- [ ] **Step 1: Write failing security tests for LAN-only IP checks & auth gates (Review Focus #3)**

Assert public WAN `Connection.RemoteIpAddress` returns `403` when `ADMIN_ALLOW_LAN_ONLY=true` EVEN if a spoofed `X-Forwarded-For: 127.0.0.1` header is attached (unless remote IP is a configured trusted reverse proxy), RFC1918/ULA/loopback passes to login, and unauthenticated `/setup/api/adapters` returns `401`.

- [ ] **Step 2: Run test to verify failure**

Run: `dotnet test tests\AnnaHub.Tests\AnnaHub.Tests.csproj --filter AdminSecurityTests`
Expected: FAIL

- [ ] **Step 3: Implement `AdminLanFilter`, `AdminAuthService` (password + `Fido2NetLib` Passkey), `AdminEndpoints`, minimal dark/purple SPA at `wwwroot/setup/index.html`, and wire `Program.cs` hosted adapters**

- [ ] **Step 4: Run full `AnnaHub` test suite & build**

Run: `dotnet test C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub\AnnaHub.sln`
Expected: PASS (0 failures)

- [ ] **Step 5: Commit**

---

### Task 6: `AnnaHubBackend` (`BackendProtocol.AnnaHub = 2`) in `Anna.Core`

**Files:**
- Modify: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\src\Anna.Core\Domain\BackendProtocol.cs`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\src\Anna.Core\Backends\AnnaHub\AnnaHubBackend.cs`
- Create: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\src\Anna.Core\Backends\AnnaHub\AnnaHubSegmentMapper.cs`
- Modify: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\src\Anna.Core\Backends\BackendFactory.cs` (or where `IChatBackendFactory` switches protocol)
- Test: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\tests\Anna.Core.Tests\AnnaHubBackendTests.cs`

**Interfaces:**
- Consumes: `AnnaHubContracts.cs`, `ReconnectingWebSocketRunner`, `RedirectResolver`
- Produces:
  - `AnnaHubBackend : IChatBackend`
  - `IReadOnlyList<HubPlatformInfo> ActivePlatforms` + `event EventHandler PlatformsChanged`
  - `Task<IList<ConversationSummary>> GetRecentConversationsByPlatformAsync(string platform, string cursor, int limit, CancellationToken ct)`
  - `Uri ResolveMediaUri(string relativeOrAbsolutePath, bool lowBandwidth)` (Review Focus #2: resolves against post-redirect HTTP origin + appends `token`)

- [ ] **Step 1: Write failing tests in `AnnaHubBackendTests.cs` for `AnnaHub v1` RPC multiplexing, `ResolveMediaUri` behind STUN 307 redirect, and `client_msg_id` echo handling**

- [ ] **Step 2: Run test to verify failure**

Run: `dotnet test tests\Anna.Core.Tests\Anna.Core.Tests.csproj --filter AnnaHubBackendTests`
Expected: FAIL

- [ ] **Step 3: Implement `AnnaHubBackend`, `AnnaHubSegmentMapper`, register `BackendProtocol.AnnaHub = 2` in factory, and add `HubPlatformTag` / `PlatformKey` metadata cleanly on `ConversationSummary`**

- [ ] **Step 4: Run `Anna.Core.Tests`**

Run: `dotnet test tests\Anna.Core.Tests\Anna.Core.Tests.csproj -c Release`
Expected: All tests PASS

- [ ] **Step 5: Commit**

---

### Task 7: `ChatSessionStore` & `ViewModels` Scheme A Platform Aggregation Cleanup

**Files:**
- Modify: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\src\Anna.Core\Domain\ConversationModels.cs`
- Modify: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\src\Anna.Core\State\ChatSessionStore.cs`
- Modify: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\src\Anna.Core\ViewModels\ChatListViewModel.cs`
- Modify: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\src\Anna.Core\ViewModels\MainAndDirectoryViewModels.cs`
- Test: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\tests\Anna.Core.Tests\HubPlatformFilterTests.cs`

**Interfaces:**
- Produces on `MainViewModel` & `ChatListViewModel`:
  - `bool IsHubMode`
  - `ObservableCollection<HubPlatformFilterChip> PlatformFilters` (`"all"`, plus active platforms)
  - `string SelectedPlatformFilter` + `RelayCommand<string> SelectPlatformFilterCommand`
  - `string PlatformQrAlertText` (surfaces `qr_required` banners)
  - `ConversationSummary.PlatformCode` (`"qq"`, `"teams"`, `"wa"`, `"line"`), `PlatformBadgeText`, `PlatformBadgeColorHex`, `ShowPlatformBadge` (true only in `"all"` view)

- [ ] **Step 1: Write failing tests for Scheme A `PlatformFilter` (`all` vs `teams` vs `line`), `IsHubMode` skipping `_teamsBackend` side-connection, and incremental `ReconcileConversations`**

- [ ] **Step 2: Run test to verify failure**

Run: `dotnet test tests\Anna.Core.Tests\Anna.Core.Tests.csproj --filter HubPlatformFilterTests`
Expected: FAIL

- [ ] **Step 3: Implement Scheme A store & VM support (`PlatformFilters`, `SelectedPlatformFilter`, `chat.updated` incremental updates, bounded memory buffer <= 80 msgs in active room)**

- [ ] **Step 4: Run `Anna.Core.Tests`**

Run: `dotnet test tests\Anna.Core.Tests\Anna.Core.Tests.csproj -c Release`
Expected: PASS

- [ ] **Step 5: Commit**

---

### Task 8: `Anna.UWP` (Windows Desktop & WP10M) Scheme A UI & Login Update

**Files:**
- Modify: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\src\Anna.UWP\Views\LoginPage.xaml`
- Modify: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\src\Anna.UWP\Views\MainShellPage.xaml`
- Modify: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\src\Anna.UWP\Views\MainShellPage.xaml.cs`

**Interfaces:**
- Consumes: `MainViewModel.PlatformFilters`, `ChatList.SelectPlatformFilterCommand`, `BackendProtocol.AnnaHub`, `ConversationSummary.PlatformBadgeText` / `PlatformBadgeColorHex` / `ShowPlatformBadge`

- [ ] **Step 1: Add `AnnaHub (Unified Multi-IM)` option to `LoginPage.xaml` (and ViewModel protocol picker)**

- [ ] **Step 2: Add compact horizontal Platform Filter chip strip above `ChatListView` in `MainShellPage.xaml`, plus platform pill badge on `ChatListView` rows, and hide `TeamsPivotItem` whenever `IsHubMode == true`**

- [ ] **Step 3: Build UWP ARM & x64 Release (clearing `ilc` first) and sign with local cert `692B4CBD968232A5EBD843180C00968176BB6629`**

Run: `MSBuild AnnaNext.UWP.sln /t:Build /p:Configuration=Release /p:Platform=ARM` and `Platform=x64`
Expected: `Build succeeded. 0 Error(s)`

- [ ] **Step 4: Deploy to Lumia 950 XL (`WinAppDeployCmd.exe`) & commit**

---

### Task 9: `Anna.Android` (SH-02L 3.4" Flip Phone) Scheme A UI & End-to-End Verification

**Files:**
- Modify: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\src\Anna.Android\LoginActivity.cs`
- Modify: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\src\Anna.Android\MainActivity.cs`
- Modify: `C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext\src\Anna.Android\Adapters.cs` (or where `ConversationAdapter` lives)

**Interfaces:**
- Consumes: `MainViewModel.IsHubMode`, `PlatformFilters`, `SelectPlatformFilterCommand`, `ConversationSummary.PlatformBadgeText` / `DisplayTitle`

- [ ] **Step 1: Add `AnnaHub` protocol selector in `LoginActivity.cs`**

- [ ] **Step 2: Update `MainActivity.cs` for Review Focus #5 (keep fixed 4-button bar `1.Chat` `2.Frd` `3.Grp` `4.Set` in Hub mode, add compact D-Pad-focusable Platform Filter strip + `*` key quick-cycle, and render `[QQ]/[Tms]/[WA]/[Line]` pill tag in `ConversationAdapter`)**

- [ ] **Step 3: Clean-rebuild `Anna.Android` Release APK, install to SH-02L (`adb -s 357776096251958`), and verify process launches cleanly (`pidof com.annanext.flip`)**

Run: `dotnet test tests\Anna.Core.Tests\Anna.Core.Tests.csproj -c Release` and `dotnet build src\Anna.Android\Anna.Android.csproj -c Release`
Expected: `46+ Passed, 0 Failed`, `0 Error(s)`, SH-02L process running without crash.

- [ ] **Step 4: End-to-End Smoke Verification (`AnnaHub` Docker Compose + PostgreSQL 19 + WP10M + SH-02L)**

Verify live `chats.list`, `QQ` + `Teams` simultaneous messaging over **1 WebSocket**, `client_msg_id` zero duplicate bubbles, `/setup` Web Admin LAN guard + Passkey/password login.

- [ ] **Step 5: Final Commit & Push**

---

## Self-Review Summary

- **Spec coverage checked**: Contracts sync (§2.1/§9), PostgreSQL 19 + JSONB + `pg_trgm` + encrypted config (§2.1/§9), single active account per platform (§6.1), `AnnaHub v1` single-WS + `/media` proxy + `/internal/adapter` (§6.2–§6.6), `/setup` Web Admin with `ADMIN_ALLOW_LAN_ONLY` + Password + WebAuthn/Passkey (§7.2), `AnnaHubBackend` & Scheme A UI on UWP & SH-02L (§7.1–§7.2). Phase 2 (`Line-rs`) and Phase 3 (`whatsmeow`) are intentionally scoped to their own follow-up plans after Phase 1 lands and validates the Hub core.
- **Type & signature consistency verified**: `HubProtocolModels.cs`, `IHubRepository`, `IPlatformAdapter`, `AnnaHubBackend`, and `MainViewModel.PlatformFilters` share consistent property and method names across Tasks 1–9.
- **Review Focus coverage verified**: All 5 high-risk failure modes are explicitly pinned to test steps in Tasks 2, 3, 4, 5, 6, 7, and 9.
