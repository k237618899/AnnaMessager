# AnnaHub Multi-IM Gateway & AnnaMessagerNext UI Redesign Spec

**Date**: 2026-12-18
**Status**: Approved
**Repositories**:
- `AnnaMessagerNext` (`C:\Users\Lacrimosa\source\repos\k237618899\AnnaMessagerNext`) — Client (`Anna.Core`, `Anna.UWP`, `Anna.Android`)
- `AnnaHub` (`C:\Users\Lacrimosa\source\repos\k237618899\AnnaHub`, to be initialized after spec approval) — Standalone Server Aggregator & Protocol Sidecars

---

## 1. Intent & Why

Enable **AnnaMessagerNext** on constrained/legacy devices (**Lumia 950 XL / Windows 10 Mobile**, **Sharp SH-02L / 3.4" non-touch Android flip phone**, and **Windows Desktop**) to act as a smooth, low-RAM, battery-friendly unified client for **QQ**, **Microsoft Teams**, **Line (`Line-rs`)**, and **WhatsApp** (`whatsmeow`).

Previously, supporting QQ + Teams directly on the client required two separate WebSocket connections, duplicated reconnection/keepalive loops, hardcoded `_teamsBackend` branches in `ChatSessionStore`, and an expanding top tab bar that does not scale to 4+ IMs on a 3.4-inch screen or limited WP10M memory. Moving aggregation, caching, protocol adapters, and media transcoding into a standalone server gateway (**AnnaHub**) reduces phone connectivity to **one persistent WebSocket** and **paged, lightweight payloads**.

---

## 2. Goals, Non-Goals & Anti-Goals

### Goals
1. **Standalone `AnnaHub` Server (C# / .NET)**:
   - Maintain persistent connections to multiple IM backends locally/in Docker, normalize messages into a single unified schema, persist multi-year conversation/message history (`JSONB` segments + `pg_trgm` fuzzy search) in **PostgreSQL 19** (`Npgsql`), and expose one lightweight multiplexed WebSocket (`/ws`) plus HTTP media proxy (`/media/...`) to clients.
   - Share `AnnaHub.Contracts` (`netstandard1.4` / C# 7.3 compatible POCO DTOs) cleanly between `AnnaHub` and `Anna.Core` via a checked-in synced contract source file (`AnnaHubContracts.cs`, or optional local NuGet package) so Docker builds and VS 2017 `obj-vs2017\` UWP builds have zero cross-repo relative-path coupling.
5. **Single-Account-per-Platform & Secure Web Admin Dashboard (`/admin` / `/setup`)**:
   - **One active account per platform** (`qq`, `teams`, `whatsapp`, `line`) simplifies directory, group-member routing, and Scheme A platform badges cleanly.
   - Embedded **Web Admin Dashboard (`/setup`)** for runtime account CRUD (add/edit/remove/enable/reconnect adapters and encrypted credentials in PostgreSQL) plus live QR Code / Line PIN pairing. Configurable **`ADMIN_ALLOW_LAN_ONLY=true`** default (restricting `/setup` to RFC1918/ULA/localhost), gated by admin password + HttpOnly session cookie, with **WebAuthn / Passkey** login/registration support.
2. **Satori-Inspired `AnnaHub v1` Protocol**:
   - Borrow Satori's cross-platform primitives (`platform`, `account_id`, native string IDs, explicit `capabilities`), tailored for a human multi-IM inbox over a single WebSocket (RPC + push events) plus HTTP media streaming/transcoding.
3. **Pluggable Adapters**:
   - **Built-in C# Adapters**: QQ (via OneBot 11 / Satori to NapCat/LLBot) and Microsoft Teams (migrated from `tools/teams-bridge/teams_bridge.py` Power Automate + OneDrive `rclone`/HTTP bridge).
   - **Thin Sidecar Adapters** (internal local WS adapter contract): Line (`adapters/line-adapter` in Rust wrapping `Line-rs`) and WhatsApp (`adapters/wa-adapter` in Go wrapping `whatsmeow`).
4. **Scheme A Unified Client UI & `AnnaMessagerNext` Cleanup**:
   - Keep a fixed 3-to-4-tab navigation layout (safe for 3.4" D-Pad phones and WP10M Pivot) with a compact **Platform Filter** (`All | QQ | Teams | WA | Line`, showing only active/configured platforms) over a unified `Chats` inbox with platform badges and monogram fallback avatars.
   - Preserve existing direct `OneBot11` and `Milky` server profiles for users who only connect directly to QQ without `AnnaHub`.

### Non-Goals
- **WeChat** is **excluded from initial waves** due to high account-ban risk and lack of stable, free long-term open-source protocol libraries. (If ever attempted later, it would plug into `AnnaHub` as a server adapter without changing client code.)
- **Real-time Voice/Video Calls (WebRTC)** across bridged IMs are out of scope for v1.
- **No direct protocol execution on phones**: `Line-rs`, `whatsmeow`, OneDrive `rclone`, and FFmpeg never run on WP10M or SH-02L.

### Anti-Goals
- Opening multiple concurrent IM WebSockets from WP10M or SH-02L when connected to `AnnaHub`.
- Expanding top-level tabs (`6.WA`, `7.Line`, etc.) on 3.4" screens.
- Sending raw platform-authenticated URLs (`my.microsoftpersonalcontent.com`, WhatsApp E2EE `.enc` blobs, Line CDN URLs) to the phone without proxying through `AnnaHub`.
- Breaking `netstandard1.4` / C# 7.3 compatibility in `Anna.Core` and `AnnaHub.Contracts`.

---

## 3. Technical Constraints

1. **Client Compilation Targets**: `Anna.Core` (and therefore `AnnaHub.Contracts` if referenced or synced) must compile cleanly under `netstandard1.4` with **C# 7.3** for VS 2017 UWP 15063 ARM/x64 `.NET Native` (`ilc.exe`) and `.NET 10` (`net10.0-android` / tests).
2. **Server Runtime**: `AnnaHub` targets **.NET 8 LTS** (or `.NET 10` depending on host/Docker image, while keeping `AnnaHub.Contracts` on `netstandard1.4`). Single Docker container (`~50–80 MB` RAM) + lightweight adapter containers/processes in `docker-compose.yml`.
3. **Network Traversal**: Must work behind **Cloudflare + Lucky STUN 301/307 redirects** (`RedirectResolver` already handles both WS and HTTP `Location` resolution and HTTPS->WS plaintext fallback). HTTP media proxy URLs must use relative paths or server-derived base URLs that respect the resolved post-redirect host/scheme and carry short-lived/scoped auth tokens.
4. **Device Resource Budget**:
   - Client keeps **1 active WebSocket** to `AnnaHub` in Hub mode.
   - Default `chats.list` page size = `30`; default `messages.history` page size = `20`; client caps active room UI buffer (`<= 80` messages) and requests thumbnails (`?thumb=1&w=256`) on Low Bandwidth / mobile devices.

---

## 4. Architecture & Approaches Considered

### Client ↔ Hub Protocol
1. **Extended OneBot 11**: Fast short-term reuse, but forces every WhatsApp JID (`8869...@s.whatsapp.net`) and Line MID (`u...`) into fake 64-bit integers and lacks server-side platform filtering/paging. *Rejected for long-term multi-IM hub.*
2. **Strict Satori v1 + Custom Extensions**: Good string-ID model, but designed for bots (no unified `chats.recent` inbox with unread/pin/mute, dual HTTP+WS transport instead of single WS on WP10M, and JSX/XML message parsing overhead). *Rejected as wire format; core data concepts adopted.*
3. **Selected — `AnnaHub v1` (Satori-Inspired Single-WS JSON + HTTP Media Proxy)**:
   - Native string IDs (`platform`, `account_id`, `chat_key`, `message_id`), capability flags per platform/chat, JSON segment arrays (directly matching `UnifiedSegment`), **1 single WS** for RPC + push events, and **HTTP `/media/{mediaId}`** for proxying/transcoding media blobs.

### Server Implementation Language
1. **Python (FastAPI)**: Fast prototyping and reuses `teams_bridge.py` as-is, but loses compile-time DTO sharing with C# `Anna.Core`.
2. **Rust / Java / Qt+C++**: Rust embeds `Line-rs` natively but still requires Go sidecar for `whatsmeow` and slows iteration; Java JVM baseline RAM (~250–400MB) is wasteful for small Docker hosts; Qt+C++ is GUI-oriented and high-friction for headless JSON/OAuth adapters.
3. **Selected — C# (.NET) Core + Thin Rust/Go Adapter Sidecars**:
   - User's strongest language (`C#`); shares `AnnaHub.Contracts` DTOs directly with `Anna.Core`; reuses existing `OneBot11` parsing, `Teams` logic, and `FFmpeg` wrapper patterns; delegates `Line-rs` and `whatsmeow` to minimal (<300 LOC) sidecars connected via internal local WebSocket.

---

## 5. High-Level System Architecture

```text
+-------------------------------------------------------------------+
|                        Server Host (Docker)                       |
|                                                                   |
|  +----------------------- AnnaHub.Server ----------------------+  |
|  |  Built-in Adapters:                                         |  |
|  |   - OneBot11Adapter  <---> NapCat / LLBot (QQ)              |  |
|  |   - TeamsAdapter     <---> Power Automate + OneDrive rclone |  |
|  |                                                             |  |
|  |  Internal Sidecar WS (/internal/adapter):                   |  |
|  |   - wa-adapter   (Go + whatsmeow)                           |  |
|  |   - line-adapter (Rust + Line-rs)                           |  |
|  |                                                             |  |
|  |  Core Hub Services:                                         |  |
|  |   - ChatIndex & PostgreSQL 19 Store (JSONB + pg_trgm search)   |  |
|  |   - ClientMsgId Echo Dedup & Self Identity Resolution       |  |
|  |   - MediaProxy & FFmpeg Transcode Cache (/media/{id})       |  |
|  |   - Setup UI / QR Code Endpoint (/setup)                    |  |
|  +-----------------------------+-------------------------------+  |
|                                | Single WS (/ws) + HTTP (/media)  |
+--------------------------------+----------------------------------+
                                 | (Direct or Cloudflare + STUN 307)
                                 v
+-------------------------------------------------------------------+
|                   AnnaMessagerNext (Phone/Desktop)                |
|  - AnnaHubBackend (implements IChatBackend over 1 WebSocket)      |
|  - Unified Chats Inbox + Platform Filter (All|QQ|Teams|WA|Line)   |
|  - Platform Badge + Monogram Fallback Avatars                     |
+-------------------------------------------------------------------+
```

---

## 6. Protocol Specification (`AnnaHub v1`)

### 6.1 Identity & Addressing (Single Active Account per Platform)
- `AnnaHub` enforces **at most one active account per platform** (`qq`, `teams`, `whatsapp`, `line`). Every connected platform entry reports `{ platform: "qq" | "teams" | "whatsapp" | "line", account_id: string, label: string, status: "connected" | "connecting" | "qr_required" | "error" }`.
- Every conversation uses a globally unique **string `chat_key`**:
  `<platform>:<native_chat_id>` (e.g. `qq:private:123456`, `wa:886912345678@s.whatsapp.net`, `line:u9f8a...`, `teams:19:abc_def@unq.gbl.spaces`), while `ContactInfo` / `GroupInfo` IDs similarly prefix `<platform>:<native_id>` so `GetGroupMembersAsync` and directory lookups stay cleanly platform-keyed without `account_id` ambiguity.
- **Sender & Chat Avatars**: `avatar_url` is either an HTTP `/media/avatar/...` path on `AnnaHub` (proxied from WhatsApp/Line/QQ) or empty string (`""`), in which case clients render the clean platform-colored initial monogram (`DisplayInitial` / `SenderInitial`).

### 6.2 Single WebSocket Envelope (`/ws`)
Auth via `Authorization: Bearer <hub_token>` or `?access_token=<hub_token>`.

- **Client -> Server Request**:
  ```json
  { "id": "req-1", "op": "chats.list", "params": { "platform": "all", "query": "", "cursor": null, "limit": 30 } }
  ```
- **Server -> Client Response**:
  ```json
  { "id": "req-1", "ok": true, "data": { ... }, "error": null }
  ```
- **Server -> Client Push Event**:
  ```json
  { "event": "message.created", "platform": "line", "account_id": "acct1", "data": { ... } }
  ```

### 6.3 Required Client RPC Operations
| Operation | Purpose | Key Params / Response |
|---|---|---|
| `auth.info` | Handshake metadata & hub capabilities | Returns hub version, enabled platforms, primary display profile, media base path |
| `platforms.list` | Active IM accounts & health | Array of `{ platform, account_id, display_name, status, capabilities, unread_total }` |
| `chats.list` | Paged aggregated inbox | Params: `platform` (`all` or specific), `unread_only`, `query`, `cursor`, `limit`; returns sorted items (`Pinned` first, then `LastMessageTime` desc) + `next_cursor` |
| `chats.pin` / `chats.mute` | Toggle pin/mute persisted in Hub PostgreSQL | Params: `chat_key`, `value` |
| `chats.mark_read` | Clear Hub unread counter & forward read receipt if supported | Params: `chat_key`, `message_id` |
| `contacts.list` / `groups.list` | Paged directory filtered by platform | Params: `platform`, `query`, `cursor`, `limit` |
| `messages.history` | Load message history before cursor | Params: `chat_key`, `cursor`, `limit`; returns `messages[]`, `next_cursor`, `has_more` |
| `messages.send` | Send unified segments | Params: `chat_key`, `client_msg_id`, `segments[]`; returns `message_id`, `timestamp` |
| `messages.recall` | Recall message where platform supports it | Params: `chat_key`, `message_id` |

### 6.4 Push Events
- `message.created`: Unified message including `client_msg_id` (if triggered by a client send) so the client updates the optimistic bubble cleanly without duplicates.
- `message.recalled` / `message.deleted`: Removes or marks recalled in active room.
- `chat.updated`: Incremental update to preview/unread/pin/mute/title (no full-list rebuilds).
- `platform.status`: Live account status transitions (e.g. Teams offline, WhatsApp `qr_required`).

### 6.5 HTTP Media Proxy (`/media`)
- `GET /media/{mediaId}?thumb=1&w=256&transcode=mp4&token=<token>`:
  - Fetches binary media from the owning adapter (or local disk cache / OneDrive / WhatsApp E2EE decryption / Line content endpoint), optionally downscales thumbnails or runs FFmpeg H.264 baseline transcode (`mp4`) for WP10M/flip phone compatibility, and streams with proper `Content-Type` and `Range` support.
- `POST /media/upload` (multipart or raw binary + `X-Mime-Type`):
  - Returns `{ "media_id": "...", "url": "/media/..." }` so clients can upload photos/voice notes once over HTTP and reference `media_id` inside `messages.send` without bloating WebSocket frames.

### 6.6 Internal Sidecar Adapter Protocol (`/internal/adapter`)
Thin sidecars (`wa-adapter`, `line-adapter`) connect locally to `AnnaHub.Server` via localhost WS (`X-Adapter-Token`):
1. `adapter.register`: Declares `platform`, `account_id`, `capabilities`, and login state (`connected` / `qr_required`, sending QR SVG/base64 PNG data for `/setup`).
2. `adapter.event`: Emits normalized raw events (`incoming_message`, `self_echo`, `chat_sync`, `contact_sync`, `read_receipt`, `status_changed`).
3. `adapter.call`: Hub invokes sidecar commands (`send_message`, `fetch_history`, `fetch_media`, `mark_read`, `recall`, `logout`).

---

## 7. Client Redesign (`AnnaMessagerNext` UI & Store)

### 7.1 Backend Architecture
- Add `BackendProtocol.AnnaHub = 2` alongside `OneBot11 = 0` and `Milky = 1`.
- Implement `AnnaHubBackend : IChatBackend` reusing `ReconnectingWebSocketRunner` and `RedirectResolver` (1 persistent WS, full STUN 301/307 support).
- **Store Simplification**: When logged in with `BackendProtocol.AnnaHub`, `ChatSessionStore` treats `AnnaHubBackend` as the sole backend (`_teamsBackend` side-connection is disabled/unused), and every `ConversationKey` uses normalized Hub keys while `ChatListViewModel.ReconcileConversations` performs zero-flash incremental updates.
- Legacy QQ + `EnableTeamsBridge` remains untouched for direct OneBot11/Milky mode during transition.

### 7.2 Scheme A UI (Unified Inbox + Platform Filter)
- **Navigation Tabs (Fixed, Never Expands)**:
  - **WP10M / Windows Desktop**: `Chats` | `Contacts` | `Groups` (with compact filter chips at the top of `Chats`: `All` `QQ` `Teams` `WA` `Line` — only displaying active platforms returned by `platforms.list`).
  - **SH-02L (3.4" Flip Phone)**: Fixed 4-button top bar `1.Chat` `2.Frd` `3.Grp` `4.Set` (no `5.Tms` squeezing the bar). A compact **Platform Filter Bar** sits just below the tab bar (or above the filter box), cyclable with D-Pad / `*` key (`Filter: [All] QQ Tms WA Line`), triggering server-filtered `chats.list(platform=...)`.
- **Conversation Row Visuals**:
  - Circular avatar (real proxied avatar when present; platform-colored initial monogram `#765CA8` QQ / `#5B5FC7` Teams / `#25D366` WhatsApp / `#06C755` Line when absent).
  - Compact platform pill tag (`QQ` / `Tms` / `WA` / `Line`) in `All` view; hidden when filtered to a single platform.
- **Web Admin Dashboard & QR Onboarding (`/setup`)**:
  - `AnnaHub.Server` hosts a built-in Web Dashboard at `/setup` for managing platform accounts at runtime (add/update/toggle/reconnect QQ, Teams, Line, WhatsApp configs persisted encrypted in PostgreSQL, plus live QR Code / Line PIN display).
  - **Access Control**:
    - Configurable `ADMIN_ALLOW_LAN_ONLY` (default `true`, checking peer IP / forwarded headers against loopback, RFC1918 IPv4, and ULA/link-local IPv6).
    - Mandatory authentication via Admin Password (Argon2id/PBKDF2 hash stored in PostgreSQL/env) issuing signed `HttpOnly` cookies, plus **WebAuthn / Passkey** credential registration and passwordless login (enabled automatically when accessed over HTTPS or localhost).
  - Mobile clients display status banners when a platform enters `qr_required` (e.g., `"WhatsApp requires QR scan in AnnaHub Dashboard"`).

---

## 8. Phased Implementation Roadmap

1. **Phase 1 — `AnnaHub` Bootstrap + Web Dashboard + QQ & Teams Migration**:
   - Initialize `AnnaHub` repo (`AnnaHub.Contracts`, `AnnaHub.Core`, `AnnaHub.Server`), **PostgreSQL 19** (`postgres:19-alpine` in `docker-compose.yml`, schema with `JSONB` segments, composite cursor indexes, `pg_trgm` text search, encrypted adapter configs, admin auth & Passkey credentials), `AnnaHub v1` WS + `/media` proxy, `/setup` Web Admin Dashboard (`LAN-only` toggle + password + Passkey), built-in `OneBot11Adapter` + `TeamsAdapter` (migrating UTF-8 BOM, self-AAD auto-detect, emoji/hostedContents fixes from `tools/teams-bridge`).
   - Add `AnnaHubBackend` + Scheme A Platform Filter UI to `AnnaMessagerNext` (sharing `AnnaHubContracts.cs`); verify end-to-end on WP10M & SH-02L.
2. **Phase 2 — `Line-rs` Sidecar (`adapters/line-adapter`)**:
   - Minimal Rust service wrapping `Line-rs`, implementing `/internal/adapter` WS + QR/Auth login via `/setup` + message/sticker/image forwarding.
3. **Phase 3 — WhatsApp Sidecar (`adapters/wa-adapter`)**:
   - Minimal Go service wrapping `whatsmeow`, implementing `/internal/adapter` WS + QR pairing via `/setup` + E2EE image/audio/video fetch for `AnnaHub`'s `/media` proxy.

---

## 9. Decisions Settled vs Left to Builder

### Settled by User & Design
- Standalone C# (.NET) `AnnaHub` project under `source/repos/k237618899/AnnaHub` + `AnnaMessagerNext` cleanup.
- Protocol: Satori-inspired `AnnaHub v1` single-WS + HTTP media proxy; **single active account per platform** (`<platform>:<native_id>` addressing).
- Cross-repo DTO sharing: `AnnaHub.Contracts` synced cleanly via checked-in contract file (zero cross-repo relative-path build coupling).
- Adapters: C# built-in for QQ & Teams; thin Rust (`Line-rs`) & Go (`whatsmeow`) sidecars; WeChat deferred.
- Storage: **PostgreSQL 19** (`postgres:19-alpine` + `Npgsql` + `JSONB` + `pg_trgm`) via `docker-compose.yml`.
- Admin & Onboarding: Runtime `/setup` Web Dashboard persisted encrypted in PostgreSQL, with configurable `LAN-only` guard + Admin Password + WebAuthn Passkey support.
- UI: Scheme A unified `Chats` inbox + platform filter, fixed tab count on flip phone & WP10M.

### Left to Builder during Implementation Planning
- Exact PostgreSQL migration runner (`DbUp` / EF Core / SQL scripts) & optional retention/archival settings.
- Exact ASP.NET Core / `.NET` SDK version installed on target Docker container (`.NET 8` vs `.NET 10`).
- Exact `Line-rs` crate version / auth token persistence format during Phase 2 spike.
