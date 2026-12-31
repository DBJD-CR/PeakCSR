<!-- markdownlint-disable MD028 -->
<!-- markdownlint-disable MD033 -->
<!-- markdownlint-disable MD041 -->

![PeakCSR](https://socialify.git.ci/DBJD-CR/PeakCSR/image?custom_description=%F0%9F%94%A5+MCSR-Style+1v1+Live+Ranked+Extension+Mod+for+PEAK&custom_language=C%23&description=1&font=Inter&forks=1&issues=1&language=1&name=1&owner=1&pattern=Formal+Invitation&pulls=1&stargazers=1&theme=Auto)

<div align="center">

[简体中文](README.md) | English

</div>

<p align="center">
  <img src="https://img.shields.io/badge/BepInEx-5.4.75301-orange?style=flat-square" alt="BepInEx 5.4.75301">
  <img src="https://img.shields.io/badge/PEAK__RANKED-1.6.0-ff69b4?style=flat-square" alt="PEAK_RANKED 1.6.0">
  <img src="https://img.shields.io/github/v/release/DBJD-CR/PeakCSR?label=Release&color=brightgreen" alt="Latest Release">
</p>

<p align="center">
  <img src="https://img.shields.io/badge/.NET-Standard%202.1-512BD4?style=flat-square" alt=".NET Standard 2.1">
  <img src="https://img.shields.io/badge/License-AGPL--3.0-blue?style=flat-square" alt="License AGPL-3.0">
  <img src="https://img.shields.io/badge/QQ_Group-2158085874-12B7F3.svg" alt="QQ Group">
</p>

<p align="center">
  <a href="https://pcsr.dbjd.cafenya.top"><img src="https://img.shields.io/badge/Portal-PeakCSR%20Ladder-296BE6?style=for-the-badge" alt="PeakCSR Ladder Portal"></a>
  <a href="https://afdian.com/a/pancakeslabs"><img src="https://img.shields.io/badge/Afdian!-%234ea94b.svg?style=for-the-badge&logo=coffee&logoColor=white" alt="Afdian"></a>
</p>

> [!TIP]
> **🧋 If PeakCSR made your ranked climbs more fun, you are welcome to buy the author a bubble tea on [Afdian](https://afdian.com/a/pancakeslabs).**
> The mod is completely free with no paid unlocks - donations are entirely voluntary and never affect gameplay or the update cadence. You can also browse the live ladder on the [PeakCSR Portal](https://pcsr.dbjd.cafenya.top).

[![Moe Counter](https://count.getloli.com/get/@DBJD-CR9?theme=moebooru)](https://github.com/DBJD-CR/PeakCSR)
<img width="256" height="256" align="right" alt="logo" src="https://github.com/user-attachments/assets/f4df664b-37f0-4f9b-b87c-535342a74d1a" />

---

# 🏔️ PeakCSR (PEAK Competitive Speedrun Ranked)

An MCSR-inspired real-time, same-seed 1v1 head-to-head competitive speedrunning ranked ladder extension mod for *PEAK*.

## 🧭 Quick Navigation

- [🎯 Why PeakCSR?](#-why-peakcsr)
- [✨ Core Features](#-core-features)
- [⚔️ Rulesets, Tiers & Zero-Sum ELO System](#️-rulesets-tiers--zero-sum-elo-system)
- [🏋️ Practice While Queuing: Offline Practice & Seamless Handoff](#️-practice-while-queuing-offline-practice--seamless-handoff)
- [📊 Personal Best (PB) Ledger & BPT Calculation](#-personal-best-pb-ledger--bpt-calculation)
- [🛡️ Fair Play & Competitive Adjustments](#️-fair-play--competitive-adjustments)
- [☁️ Global Cloud Ladder & Multi-Stage Settlement Verification](#️-global-cloud-ladder--multi-stage-settlement-verification)
- [💬 Global Chat, Notices & Highlights](#-global-chat-notices--highlights)
- [🎮 UI Navigation & Hotkeys](#-ui-navigation--hotkeys)
- [💡 Usage Tips & Network Notes](#-usage-tips--network-notes)
- [⚙️ Configuration & Mod Settings](#️-configuration--mod-settings)
- [📦 Installation & Local Build Guide](#-installation--local-build-guide)
- [📄 License, Third-Party Notices & Acknowledgements](#-license-third-party-notices--acknowledgements)

---

## 🎯 Why PeakCSR?

Compared to **MCSR (Minecraft Speedrunning Ranked)**, vanilla `PEAK RANKED (v1.6.0)` provides an outstanding networking and timing foundation, yet it lacks the very soul of competitive speedrunning—**a real-time, synchronized 1v1 Ranked Ladder**:

- **Vanilla Ranked (`1v1 Ghost Duel`) is an asynchronous race against recorded ghosts**: Players only race against historical ghost recordings left by others, lacking the thrill and pressure of live head-to-head competition. Furthermore, it uses a **non-zero-sum ELO** system (when an opponent's ghost is defeated while they are offline, they do not lose ELO), limiting the competitive stakes of the ladder.
- **Vanilla `Live Race` is an unrated custom lobby**: Although it features real-time same-seed racing, opponent ghost synchronization, and baseline anti-cheat, it is designed as a casual custom lobby for up to 32 players, without automated matchmaking, zero-sum ELO settlement, or tier progression.

Built upon the rock-solid `Live Race` infrastructure, `PeakCSR (PCSR)` deeply integrates real-time head-to-head speedrunning with a rigorous zero-sum ranked ladder—completing the competitive puzzle that the *PEAK* speedrunning community has been waiting for!

### 🆚 PCSR vs. Vanilla PEAK RANKED Comparison

| Dimension | `PEAK RANKED` | `PeakCSR` |
| --- | --- | --- |
| **Ranked Match Format** | Asynchronous `1v1 Ghost Duel` | **Real-Time Same-Seed 1v1 Head-to-Head Racing** |
| **Ladder Scoring System** | Non-zero-sum ELO (defeated ghosts do not lose ELO) | **Zero-Sum ELO + Climb Progress Compensation + Win/Loss Floors + Anti-Boost Decay** |
| **Matchmaking & Hosting** | Manual lobby browsing & custom room creation only | **One-Click Ranked Queue + Room Magic Isolation + Auto Lobby Convergence** |
| **Queue Waiting Experience** | Idly waiting inside a lobby for an opponent | **Practice While Queuing: Offline solo practice + background auto-matchmaking & handoff** |
| **Survival & Stakes** | Respawns enabled by default or standard race timing | **Sudden Death (no respawns; dying or quitting to menu results in an immediate loss)** |
| **In-Match Map Reroll** | No in-match mutual seed reroll mechanism | **30s Two-Player Reroll Vote + Void & Auto-Rematch from Main Menu** |
| **Blind-Run Protection** | Masks map only in lobby; reveals seed & biome once started | **Full Blind-Run Masking until match conclusion** |
| **In-Match Racer Privacy** | Renders up to 4 opponent ghosts; HUD shows opponent items & extra stamina | **Racer view forcibly hides opponent 3D ghosts and item slots** |
| **Climb Progress Accuracy** | 4% abnormal jump when lighting campfires; single-biome summit stops at 81.4% | **Custom geometric algorithm computing continuous progress via weighted arc length along the route** |
| **Personal Bests (PB/BPT)** | Basic local records only | **All-Peak / Ascent / Sprint / Segment PB Ledger + Exclusive-Layer BPT (Best Possible Time) calculation, preserved across updates** |
| **Chat & Community** | In-match text chat only; "Always" visibility toggle still hides chat in the main menu | **Visible on Title screen + Global / Room dual channels + Server-wide Lobby Chat + Post-match Highlight Broadcasts** |
| **Announcements & Notices** | No built-in announcement system | **Cloud Inbox (Markdown rendering) + Banner / sound / chat / inbox four-channel broadcast** |
| **Physics Exploit Guards** | Baseline `RunSentinel` monitoring | **Targeted patches blocking `Scout Cannon + Backpack` and `Chain Launcher / Anti-Grav Rope + Bounce Mushroom` exploits** |
| **Disconnect Resilience** | Default network connection settings | **Automated Photon transport hardening to prevent drops + local persistence & auto-retry for offline match reports** |

## ✨ Core Features

### 🔍 Smart 1v1 Matchmaking & Room Magic Contract

- **Dedicated Magic Isolation**: Encodes the `Playstyle + Format + Ascent Level (-1 ~ 8) + Rated/Unrated flag` into the room's `AutoEndMs` magic number (new base `150000`). This naturally isolates PCSR ranked rooms from vanilla casual lobbies, gives each playstyle its own matchmaking pool, and automatically prefixes PCSR rooms with a distinct `[PCSR 1v1]` tag in the lobby browser.
- **Automatic Dual-Lobby Convergence**: When two players queuing for the same ruleset create waiting lobbies almost simultaneously, the matchmaker detects the rival room after a brief minimum room age, abandons the newer empty lobby, and seamlessly migrates both players into a single room—eliminating the deadlock of two players waiting in separate lobbies.
- **Real-Time Protocol Handshake (`SYN / ACK / PING`)**: Upon joining a room, both clients automatically exchange SteamIDs, cloud-authoritative ELOs, rated flags, protocol versions, and mod SemVer versions over the live channel. Periodic `PING` heartbeats are maintained throughout the match to detect stale "ghost lobbies" and half-open connections.
- **Live Queue Telemetry Panel**: An independent 8-second heartbeat refreshes global online player counts, displaying waiting players, active players in matches, and visual ratio bars across all three core formats (`Standard All-Peak / Hardcore Ascent / Biome Sprint`).

### ⚡ Match Lifecycle & In-Match Interactions

- **Sudden Death Rules**: Respawning is strictly disabled in ranked matches. If either player dies during a run, clicks Forfeit, or presses `ESC` to return to the main menu before summiting (triggering the `LEAVE` protocol), the opponent is immediately awarded the victory.
- **Millisecond Summit Arbitration**: Driven by the native `stats.won` summit signal and `PEAK` protocol timestamps with a `1.5s` symmetric acknowledgment window. If both players finish within **`16ms` (one frame of sampling resolution)** of each other, the match is ruled a rare "Simultaneous Summit Tie" and voided (`±0` ELO).
- **30s Two-Player Reroll Vote**: After 60 seconds into a match, either player can initiate a 30-second map reroll vote (draw vote, forfeit, and ESC quit unlock at 60s as well). Once accepted, the match is settled as void (no ELO for either side); both players return to the main menu after **3 seconds** and automatically re-queue with the same ruleset, preferring the original opponent. If a different opponent is matched, the room is dropped and the search retries (up to 3 times).
- **Dedicated Post-Match Report Window**: Pops up symmetrically the moment a match concludes, featuring **animated ELO number rolling** and **dual pre-/post-match progress bar tweening**. It displays base ELO delta, progress compensation, floor adjustments, per-segment and cumulative split times with color-coded diffs, and one-click buttons for `Main Menu` or `Rematch`.

## ⚔️ Rulesets, Tiers & Zero-Sum ELO System

Both the C# client and the Cloudflare Worker backend share a single source of truth ([`shared/rating-rules.json`](shared/rating-rules.json:1)), ensuring local ELO estimates and cloud-authoritative settlements match to the exact point.

### 🏁 Three Core Formats, Playstyles & Difficulty Multipliers

| Format Name | Enum Identifier | Description | Base Mode Factor |
| --- | --- | --- | --- |
| **Standard All-Peak** | `StandardAllPeak` | Full-mountain standard speedrun from Shore all the way to the Peak | `1.00x` (`0.75x` on `Tenderfoot`) |
| **Hardcore Ascent** | `HardcoreAscent4` | Full-mountain climb under high Ascent modifiers, granting higher ELO multipliers as Ascent increases | `1.06x` ~ `1.75x` by Ascent |
| **Biome Sprint** | `BiomeSprint` | Fast-paced short dash across a randomly selected single biome segment | Per-route Multiplier × Ascent Multiplier |

#### 🥋 Playstyle Dimension: Pure Body (`PureBody`)

A mutually exclusive, orthogonal toggle that applies to every format and ascent:

- **Restrictions**: No luggage or revive statues may be opened; you climb using only natural world spawns (e.g. bounce shrooms, magic beans) and pure skill.
- **Gems & Amulets**: Can be picked up, but their abilities cannot be activated; inserting amulets into statues to trade for the Scout's Honor remains allowed.
- **Isolation**: Pure Body uses its own room-magic pool and matchmaking pool (never mixes with Standard) and keeps a completely separate PB ledger.
- **ELO Multiplier**: Multiplies the base ELO weight by `1.20x` (floors and progress compensation are unaffected).
- **Practice Support**: The restrictions also apply in practice mode for solo testing.

#### 📈 Ascent Multipliers & Win/Loss Floors

- **Ascent Difficulty Multiplier Table**:
  - `Tenderfoot`: `0.75x`
  - `Peak (Standard)`: `1.00x`
  - `Ascent 1`: `1.06x`
  - `Ascent 2`: `1.12x`
  - `Ascent 3`: `1.18x`
  - `Ascent 4`: `1.20x`
  - `Ascent 5`: `1.35x`
  - `Ascent 6`: `1.50x`
  - `Ascent 7`: `1.60x`
  - `Ascent 8`: `1.75x`
  - **Biome Sprint Ascent Mapping**: Under Biome Sprint, `Ascent 4` maps to `Ascent 3` (`1.18x`) and `Ascent 8` maps to `Ascent 7` (`1.60x`); other formats are unaffected.
- **Minimum Win ELO Floor**:
  - Standard All-Peak / Hardcore Ascent: `8 × Ascent Multiplier` (rounded; e.g., `+8` on `Peak`, `+14` on `Ascent 8`; capped at `+12` for high-ELO players at `1650+`).
  - Biome Sprint: `2 × Ascent Multiplier` (floored; e.g., `+2` on `Peak`, `+3` on `Ascent 8`).
- **Biome Sprint Route Factors**: The factor depends on the rolled route — route 1 (Shore) `0.16x`, route 2 (Tropics/Roots) `0.20x`, route 3 (Alpine/Mesa) `0.26x`, route 4 (Caldera/Gloom) `0.40x` — then multiplied by the Ascent multiplier.
- **Minimum Loss ELO Floor**:
  - Standard All-Peak / Hardcore Ascent: At least `-6` ELO on loss; Biome Sprint: base `-1` ELO on loss. Does not scale with Ascent multipliers.
  - When the ELO gap between players exceeds `650`, the `-6` floor is reduced to `-3` (retaining a minimum deduction of `1` point), offering leniency when lower-rated players challenge top-tier opponents.

### 🎖️ Six Tiers & Roman Numeral Subdivisions

Tier thresholds and color palettes follow the classic MCSR style: Gray / White / Gold for lower tiers, and Emerald / Diamond / Netherite Purple for higher tiers. Each major tier is automatically divided into three subdivisions—**`I` → `II` → `III`** (higher Roman numerals indicate higher rating within the tier)—while the top tier has no subdivisions.

| Tier Name | Identifier | ELO Threshold | Subdivisions | Signature Palette (Dark / Light BG) |
| --- | --- | --- | --- | --- |
| **Sherpa** | `SHERPA` | `2000+` ELO | None | `#9A30C7` Netherite Purple / `#6A1B8F` Deep Purple |
| **Alpinist** | `ALPINIST` | `1500 ~ 1999` ELO | `I 1500+` / `II 1650+` / `III 1800+` | `#55FFFF` Diamond Cyan / `#007A7A` Deep Teal |
| **Climber** | `CLIMBER` | `1200 ~ 1499` ELO | `I 1200+` / `II 1300+` / `III 1400+` | `#55FF55` Emerald Green / `#1E7E1E` Forest Green |
| **Hiker** | `HIKER` | `900 ~ 1199` ELO | `I 900+` / `II 1000+` / `III 1100+` | `#FFAA00` Gold / `#A86A00` Dark Gold |
| **Scout** | `SCOUT` | `600 ~ 899` ELO | `I 600+` / `II 700+` / `III 800+` | `#FFFFFF` Pure White / `#555555` Steel Gray |
| **Tenderfoot** | `TENDERFOOT` | `0 ~ 599` ELO | `I 0+` / `II 400+` / `III 500+` | `#AAAAAA` Light Gray / `#5A5A5A` Charcoal Gray |

### 🧮 K-Factors, Vanilla Seed Soft-Reset, Progress Compensation & Anti-Boost

- **Vanilla RANKED Seed Soft-Reset**: When entering PCSR for the first time with no match history, your initial seed ELO is automatically soft-calculated from your vanilla `PEAK RANKED` rating using `1000 + (VanillaELO - 1000) × 0.5` (clamped between `850 ~ 1500`).
- **Three-Stage Dynamic K-Factor**: `K = 50` during the first `10` Placement Matches; `K = 40` for regular matches; `K = 32` for high-ELO players at `1650+` (scale denominator `650.0`, total ELO clamped to `100 ~ 5000`).
- **Climb Completion & Height-Gap Compensation**:
  - **Dominant Win Bonus**: Winners who summit with a lead earn a supplementary bonus scaled linearly by the progress gap; it maxes out once the lead reaches `25%`, worth `+6` on full-peak and `+2` on biome sprint (identical in placement and regular play, and not scaled by ascent multipliers).
  - **Close-Loss & Completion Relief**: Losers who climb past `30%` receive ELO loss relief scaled by their completion percentage (up to `+12` relief in placement, `+6` in regular play), further adjusted by the progress gap between both players (narrow losses lose less ELO; total modifier capped at `±14` in placement and `±7` in regular play, and never exceeds the minimum loss floor).
- **Anti-Boost Policy**:
  - **Same-Opponent Frequency Cap**: Uses a sliding `30-minute` window anchored at the **current match's start time** (encounters are recorded at settlement time, and the weight is locked at match start so the pre-match notice always matches final settlement). Having `2` prior encounters in that window (this match is the 3rd) reduces ELO weight to **`0.5x`**; having `3` or more prior encounters (this match is the 4th or later) sets weight to **`0.0x` (no ELO change)**.
  - **Wide ELO Gap Decay**: When the ELO difference between two players exceeds `650`, settlement weight is halved to **`0.5x`**.

## 🏋️ Practice While Queuing: Offline Practice & Seamless Handoff

Say goodbye to staring at an empty lobby screen! Switch the ruleset panel to `Unrated (Practice Mode)` to launch **Offline Practice + Background Auto-Matchmaking** with a single click:

1. **Zero-Pollution Offline Solo Runs**: Switches Photon into Offline Mode and loads a map matching your selected ruleset. A dedicated Practice HUD at the top of the screen displays your live climb timer alongside your background queue elapsed time.
2. **Three-Layer Isolation Guard**: Practice runs still track splits for your reference, but **never overwrite local ranked PBs, never pollute match history, and never upload records to the cloud**.
3. **3-Second Countdown & Auto-Handoff**: A background probe continuously polls global lobbies while you climb. The moment a compatible public ranked room is found, a **3-second countdown** triggers → automatically returns to the main menu → reconnects to Photon online → performs a final last-second room validity check → and hands control over to the ranked coordinator for standard handshake and match start! If the candidate room expires in transit, it automatically falls back and restarts a fresh practice run without manual intervention.

## 📊 Personal Best (PB) Ledger & BPT Calculation

### 🏅 Personal Bests (PB) & Best Possible Time (BPT)

Under the `My Profile → Best Times` tab, the mod maintains a two-way cloud-synced PB ledger. Breaking a record triggers a golden top-screen celebration banner and sound effect after the match, and supports:

- **Four-Dimensional PB Tracking**: Tracks your `Standard All-Peak PB`, dedicated `Ascent 7 / Ascent 8 PBs`, `Biome Sprint PBs`, and `Full-Run Segment Net PBs` across all 10 collectible biomes—accurate to the millisecond with achievement timestamps.
- **Per-Playstyle PB Ledgers**: The `Best Times` tab now has a `Standard / Pure Body` playstyle toggle; each playstyle maintains independent full-peak, ascent, sprint, segment PBs and BPT. PB-break banners also indicate the playstyle.
- **Average Time Statistics**: Toggle between `Best / Average` views at any time. Average full-run completion time counts **winning summited runs** only, while average segment time includes any valid segment completion regardless of match outcome. Averages are computed on the fly from `completion count + cumulative time` in your local ledger. The global speedrun board's Average view (including biome overview leaders) requires at least **10** valid samples to rank.
- **Automatic Exclusive-Route BPT Calculation**: Automatically combines your fastest historical segment PBs across the mountain's four mutually exclusive topological layers to calculate your theoretical Best Possible Time (and highlights your optimal route or which biome layer is still missing):
  - **Layer 1 (Mandatory)**: `SHORE`
  - **Layer 2 (Either/Or)**: `TROPICS` **or** `ROOTS`
  - **Layer 3 (Either/Or)**: `ALPINE` **or** `MESA`
  - **Layer 4 (Consecutive Pair Either/Or)**: `CALDERA` → `THE KILN` **or** `GLOOM` → `THE CITADEL`

*(Note: `PEAK` summit time is merged into the final segment; `NADIR` segment PBs are tracked independently and excluded from standard All-Peak BPT.)*

## 🛡️ Fair Play & Competitive Adjustments

To ensure a level playing field, PCSR introduces several competitive adjustments over vanilla `PEAK RANKED`:

- **Full-Pipeline Blind-Run Masking**: Until a match officially concludes, the **map index, biome names, route names, and map seed** are masked with hidden placeholders across the top-left timer card, Race board header, airport Boarding Pass, Lobby Browser, and the in-game `CustomRunModal` (`F11`)—even redacting live log output—eliminating seed scouting and lobby cherry-picking.
- **Racer View Anti-Peeking**:
  - While racing, opponent 3D ghost models are hidden (`MaxVisible = 0`) to prevent route-following, and the opponent's **inventory item icons** are hidden on the HUD.
  - **Spectator Exemption**: Spectators can view real-time 3D player movements and full HUD status for all racers. *(If you discover an opponent abusing spectator mode with a secondary account to gain an unfair advantage, please report them to us with evidence.)*
- **Anti-Cheat & Exploit Guards**: PCSR intercepts and logs three major exploits without affecting any normal gameplay mechanics (see [`PCSR Anti-Cheat Documentation`](docs/PCSR_ANTI_CHEAT.md:1) for technical details).
- **Behavior Penalties & Inbox**: Ending a match within the first 120 seconds via forfeit/quit/disconnect-loss, or repeatedly initiating reroll/draw votes early, is tracked by behavior detection. Unmarked accounts get a warning on the 2nd strike within a 2-hour window and are marked with a 30-minute match cooldown on the 3rd; marked accounts get a warning on the 1st strike and a cooldown on the 2nd, escalating through 6h / 24h / 3d / 7d / 14d. A record is kept in the Inbox.
- **Stricter Disconnect Loss**: If a disconnecting player trails by more than 20%, the match is settled as a loss (winner gains ELO normally, loser loses normally); otherwise it is still voided. Disconnects while trailing by ≥ 5%, and disconnects while trailing > 10% with the opponent at ≥ 90% progress, are reported to the cloud backend for statistics, cooldowns, and bans.

## ☁️ Global Cloud Ladder & Multi-Stage Settlement Verification

The PCSR backend is powered by **Cloudflare Workers + D1 SQLite**:

- **SHA-256 Cryptographic Signatures**: Every match report signs `InviteCode | ReporterSteamID | OpponentSteamID | Winner | Seed | Ascent | Format | Playstyle | SeedELOs | VoidFlag | SharedSalt` using a 16-char hex `SHA-256` digest to prevent payload tampering.
- **Progressive Verification Channels**:
  1. **Channel A (Dual-Client Consensus)**: Both players report the same match with identical winner, seed, and ruleset—settling immediately and merging both players' split tables.
  2. **Channel B (PCSR Server Cross-Check)**: The cloud worker pulls the authoritative match snapshot from PCSR's own VPS room server and settles based on server facts—even if a client lies, the VPS record prevails. Clients also write their finish time or loss result into the VPS room upon settlement.
  3. **Channel C (Reporter Self-Loss)**: When the losing player dies or presses `ESC` to quit to the main menu, their client immediately reports a self-loss, settling the match in seconds without waiting for the opponent.
  4. **Channel D (Convergence Window & Void on Unverified Wins)**: A self-reported win that still lacks VPS verification or dual-client consensus after a 60s convergence window is voided (no ELO gain or loss for either side); administrators can still audit or roll back records at any time.
- **Traffic Ownership**: PCSR ranked rooms run on PCSR's own VPS, while `RANKED`'s built-in leaderboards, rating queries, run uploads, and manually created vanilla `Live Race` lobbies connect directly to the official `RANKED` servers (an outage of `RANKED`'s own services only affects those vanilla features, not PCSR ranked settlement).
- **30s Disconnect Observation Window**: If a network drop occurs mid-match, win/loss arbitration is frozen for a **`30s` observation window**. If connection and opponent heartbeats recover within the window, the match resumes seamlessly; otherwise, the match is safely **Voided (no ELO penalty for either player)** and the lobby is retired automatically.
- **Offline Pending Report Queue**: If Cloudflare is temporarily unreachable at the moment of settlement, match reports and new PBs are persisted to disk and retried automatically in the background with exponential backoff (including fresh TLS session reconstruction on SSL/TLS handshake failures) until authoritative ELO is confirmed!

## 💬 Global Chat, Notices & Highlights

### 💬 Dual-Channel Chat (Now Works on the Main Menu!)

PCSR enhances the native bottom-left chat box of `PEAK RANKED` while keeping its original look:

- **Fixes Vanilla "Always Show" Toggle**: In vanilla `PEAK RANKED`, setting *When to show → Always* only passes the mode check, but the scene check still restricts it to `Level_*` and `Airport`, so chat remains invisible on the main menu. On first launch, PCSR automatically sets *When to show* to *Always* and allows the main menu scene (one-time setup only; manual changes you make afterwards are respected).
- **Global / Room Channels**:
  - A **`Global` / `Room`** pill switcher sits directly above the chat box; press **`Tab`** while typing to switch quickly. The two channels keep completely separate message buffers and scrollback histories.
  - **Global Channel**: Connects to PCSR's official VPS chat service (an independent WebSocket, completely isolated from RANKED's match connection). Chat live whether you are idling on the main menu or in another match, with automatic exponential-backoff reconnects and catch-up on missed messages.
  - **Room Channel**: Only available while in a room. Messages are sent over the current match connection and visible only to racers and spectators in that room. While waiting for a match on the main menu, once the room WebSocket connects you can already chat with your opponent.
  - **Offline Fallback**: If not connected to any room or the global channel is temporarily offline, you can still type and press Enter in the chat box with local echo.
  - **Spectator-Friendly**: Pressing `Tab` to switch channels while typing does not trigger spectator player-switching; spectator `Tab` jumping outside chat remains completely unchanged.
- **Extended History Scrollback**: When chat is expanded in typing mode, message capacity increases from vanilla's 64 up to **200** entries with a smoothly expanding viewport, supporting mouse wheel and `PageUp`/`PageDown` scrolling.

### 📢 Official Notices, Inbox & Priority Broadcasts

The mod includes a built-in inbox connected to the **PluginCenter** notification platform:

- **Normal Notices (`NOTICE` / `BUGFIX`)**: Quietly written to the Inbox and light up the title-bar red dot (updated in real time). Supports Markdown rendering (headings, bold/italic, strikethrough, code blocks, tables, lists, quotes, and hyperlinks); clicking an entry opens a neatly formatted detail popup.

### 🎉 Global Highlight Broadcasts & Version Reminders

In the **Global chat channel**, players can see exciting moments from the community in real time (shown as colored system text; each player's client renders them in their own UI language):

- **Photo Finish**: In a public rated match where both players summited, the finish-time gap is **≤ 2.5 seconds** (above the 16ms tie threshold).
- **PB Breaks & World Top 1 (by Playstyle & Format)**:
  - Personal PB broadcasts: new personal bests in **Full-Peak Standard** (including **Pure Body Full-Peak**), **Ascent 7**, and **Ascent 8** (with time gained).
  - World Top 1 change broadcasts: **Standard Full-Peak, Pure Body Full-Peak, Ascent 7, Ascent 8, and all Segment PBs** (tracked separately for Standard / Pure Body; only broadcast when the global #1 record is beaten or changes hands).
- **Tier Promotions**: Celebrates promotions to **Alpinist (`1500+`)** and **Sherpa (`2000+`)** only.
- **Cloud Version Reminders**: When a new mod version is released on the cloud, a gentle reminder appears in your local chat box once you return to the main menu or Airport—never interrupting an active match.
- You can freely toggle Global Chat, chat sounds, and highlight display in `PCSR Manual → Mod Settings → Global Chat`, or turn off `Share My Highlights` individually.

## 🎮 UI Navigation & Hotkeys

PCSR adopts the exact same native visual language as `PEAK RANKED` (blue-and-white title bar, parchment section boxes, rounded pill buttons) and injects a native **`PCSR 1v1` wooden sign** onto the main menu signpost (displaying your live tier icon, tier color, and ELO, or a live elapsed timer while queuing).

| Interaction / Hotkey | Function |
| --- | --- |
| **Click the `PCSR 1v1` sign on the main menu** | Open the PCSR Ranked Center main window |
| **`F10`** *(rebindable in `PCSR Manual → Mod Settings`)* | Toggle the PCSR Ranked Center window at any time |
| **`Esc`** | Close the currently open PCSR Ranked Center, Leaderboard, Match Report, Profile Card, or PCSR Manual |
| **Title Bar `中文 / EN` Button** | Hot-swap UI language between Simplified Chinese and English at runtime |
| **Title Bar `Inbox` Button** | View official cloud notices / update announcements / behavior warnings and cooldown notices |
| **Bottom-Left Chat `Y` Key** *(vanilla chat key)* | Open the chat input box; while typing press **`Tab`** or click the pills above to switch `Global` / `Room` channels; `Esc` exits input |
| **Chat Top `Global / Room` Pills** | Switch the chat channel you are reading and sending to |
| **While Spectating: `Tab` / `F` / Mouse Wheel** | `Tab` cycles racers; `F` toggles attach/free flight (`WASD` move, `Shift` fast in free flight); mouse wheel zooms in/out when attached (zoom to `0` for close-up/optional first-person view with mouse look suppressed when first-person follow is enabled) |
| **Title Bar `My Profile` Button** | Open the 3-tab Player Profile Card: customize your nickname, favorite/disliked biomes, and country flag |
| **Title Bar `PCSR Manual` Button** | Open the 4-tab manual: Quick Start / Rulesets & Rating / Mod Settings / About PCSR, with live cloud status and mod version in the footer |

### 🖼️ Interface Preview

<img src="https://github.com/user-attachments/assets/f3031dfc-8d2b-46d6-b011-5849ef1ed325" width="100%" alt="Ranked Center" />

<img src="https://github.com/user-attachments/assets/b7bb48af-6fa6-4cb4-839f-9852750ae48f" width="100%" alt="Leaderboard" />

<img src="https://github.com/user-attachments/assets/16b2e4ef-d853-4a37-b779-cb97742ffc3a" width="100%" alt="Player Profile" />

<img src="https://github.com/user-attachments/assets/d223b866-7c10-482f-80f9-004f85edb576" width="100%" alt="Match Result" />

## 💡 Usage Tips & Network Notes

> [!TIP]
> **🌐 Ready Out of the Box: Official Priority Relay by Default**
> PCSR ships with an **official priority relay** (`pcsr.dbjd.cafenya.top`) so players in Mainland China can connect directly without any VPN or proxy. If the relay is unreachable, the mod automatically falls back to the official **Cloudflare Workers + D1** endpoint. You can also pick a channel manually under `PCSR Manual → Mod Settings → Endpoint`.

1. **Automatic Dual-Channel Failover**:
   - Global leaderboards, authoritative ELO settlement, match history, split comparisons, profile customization, PB cloud sync, and minimum version checks are served by the official relay first, then **Cloudflare Workers + D1**.
   - If both channels are unreachable, the mod gracefully degrades to local mode (showing local ELO estimates and queuing reports/PBs locally for automatic background retry once the network recovers).
2. **Keep Your Connection Stable During Matches**:
   - Real-time synchronization and handshake heartbeats for PCSR ranked matches run over PCSR's own VPS room channel (via the `RANKED Live` client protocol). **Do not switch networks (e.g., toggling Wi-Fi, switching VPN/proxy nodes, or restarting network adapters) during countdowns, level loading, or active runs**, as this will interrupt the connection and may void the match.
3. **Do Not Delete Local Config Files When Reports Are "Pending"**:
   - If the post-match report indicates that it is waiting for cloud verification or retry, your match report is safely stored in the local pending queue. Simply stay connected—the mod will automatically resend it when opening the menu or on the next launch. **Do not manually delete `.json` data files inside the config directory.**
4. **Keep the Mod Updated**:
   - The ranked queue enforces strict version consistency and cloud minimum-version gating. When a new release or balance update is published, outdated clients will be blocked from queuing—please update promptly via your mod manager.
5. **Maintain a Clean Competitive Mod Environment**:
   - Do not load third-party non-allowlisted mods that alter movement speed, stamina consumption, gravity, or provide ESP/teleportation while playing ranked matches, as this will trigger integrity checks and result in voided matches or ladder bans.
   - For the first 60 seconds of a match, reroll votes, draw votes, forfeit, and ESC quit are locked. Repeated early forfeits/quits trigger behavior warnings and match cooldowns, and severe cases may be banned.
   - You will not be able to enter ranked matches if non-allowlisted mods are active.

## ⚙️ Configuration & Mod Settings

Common options are built directly into the in-game **`PCSR Manual → Mod Settings`** tab—no manual file editing required. The configuration file is automatically generated at `BepInEx/config/com.peakcsr.ranked1v1.cfg` after first launch.

### In-Game Configurable Options

| Manual Group | Section | Key | Default | Description |
| --- | --- | --- | --- | --- |
| General | `[General]` | `ToggleMenuKey` | `F10` | Hotkey to toggle the PeakCSR 1v1 Ranked Center window |
| General | `[General]` | `PreferChineseUi` | `true` | Default UI language on startup (can be hot-swapped in-game at any time) |
| General | `[Privacy]` | `StreamerMode` | `false` | Streamer Mode: replace opponent IDs on HUD with randomized aliases locally |
| General | `[Audio]` | `EnableSfx` | `true` | Enable custom PCSR sound effects |
| General | `[Audio]` | `SfxVolume` | `0.8` | Global volume multiplier for PCSR sound effects (`0.0 ~ 1.0`), multiplied with the game's master SFX slider |
| Spectator Settings | `[Spectator]` | `DefaultAttachDistance` | `0` | Default Attach Distance: initial camera distance when entering spectator mode, switching racers with `Tab`, or re-attaching with `F` range `0 ~ 80`; `0` attaches in first person |
| Spectator Settings | `[Spectator]` | `FirstPersonLookAtZeroDistance` | `true` | Zero-Zoom First-Person Look: at zoom distance `0`, smoothly adopts the followed racer's live look direction and suppresses mouse look; zooming out restores free mouse look |
| Spectator Settings | `[Spectator]` | `FirstPersonItemOpacity` | `1` | First-Person Held Item Opacity: opacity of the followed racer's held item, rendered with original item materials |
| Spectator Settings | `[Spectator]` | `SyncNativeHud` | `true` | Sync Native HUD: while attached, mirrors the followed racer's stamina, extra stamina, afflictions, and hotbar/backpack onto the game's native HUD |
| Spectator Settings | `[Spectator]` | `HudStaminaSfx` | `true` | Spectator Low-Stamina Sound: plays the low-stamina alert sound when the followed racer runs out of stamina while native HUD sync is active |
| Spectator Settings | `[Spectator]` | `WorldSyncEnabled` | `true` | Sync World Items & Structures: shows racers' dropped/placed items and opened luggage in spectator view |
| Spectator Settings | `[Spectator]` | `PlacementShowAll` | `false` | Show All Racers' Placements: shows both racers' placements with slight per-slot tinting |
| Spectator Settings | `[Spectator]` | `NumbHudMask` | `true` | Sync Numb HUD Mask: hides the native stamina bar and shows the mushroom hallucination overlay when the followed racer is Numb |
| Spectator Settings | `[Spectator]` | `BlindWhiteout` | `false` | Sync Blind Whiteout: shows a whiteout overlay in attached first-person view when the followed racer is blinded (reduced by photosensitivity mode) |
| Spectator Settings | `[Spectator]` | `NoUi` | `false` | No UI Mode: hides the bottom-left native stamina bar and bottom-right hotbar/backpack during spectating and replays (also hides the replay hidden-bar hint text) |
| Spectator Settings | `[Spectator]` | `NoUiHideTop` | `true` | No UI Also Hides Timer & Status Sync: when No UI is on, also hides the top-left timer card and top-right status sync panel |
| Replay Settings | `[Replay]` | `DefogEnabled` | `true` | Replay Defog: clears fog and fake mountains when on; when off, keeps native fog synced to the followed racer's biome and campfire reveal state |
| Global Chat | `[ChatRoom]` | `EnableGlobalChat` | `true` | Connect to the global public lobby chat channel to chat live in menus or matches |
| Global Chat | `[ChatRoom]` | `EnableGlobalChatSfx` | `true` | Play notification sounds for other players' global messages and highlights |
| Global Chat | `[ChatRoom]` | `EnableGlobalHighlightDisplay` | `true` | Show highlight broadcasts in the Global channel |
| Global Chat | `[ChatRoom]` | `EnableShareHighlights` | `true` | Allow broadcasting my own highlights to Global Chat |

## 📦 Installation & Local Build Guide

### 📥 Player Installation Steps

1. Make sure you have **Thunderstore Mod Manager** or **r2modman** installed and select the game *PEAK*.
2. Install the required dependencies:
   - `BepInEx-BepInExPack_PEAK-5.4.75301`
   - `PeakCode-PEAK_RANKED-1.6.0` (PeakCSR relies on its underlying Live Race networking services and native UI components)
3. Install `DBJD-CR-PeakCSR` (or import the release `.zip` package via **Import local mod** in your mod manager).
4. Launch the game and click the **`PCSR 1v1`** wooden sign on the right side of the main menu (or press **`F10`**) to start climbing the ladder!

### 🛠️ Developer Local Build

This project is built with the modern `.NET SDK` (targeting `netstandard2.1`). The version number uses `manifest.json` as its single source of truth and automatically generates `src/Boot/PluginVersion.g.cs` via `tools/gen-version.ps1` before compilation:

```powershell
# 1. Optional: Create local.props in the repo root to override GameManagedDir and ProfileDir,
#    or set the environment variables $env:PEAK_MANAGED_DIR and $env:PEAK_PROFILE_DIR

# 2. Run the all-in-one build, logo generation, audio deployment, Thunderstore packaging & mods.yml sync script
.\build.ps1

# 3. Developer build for local troubleshooting: defines PCSR_DEV and compiles in the
#    live log window (tails LogOutput.log). No Thunderstore zip is produced in this mode.
.\build.ps1 -Dev
```

Once built, artifacts are automatically deployed to your Thunderstore Profile under `BepInEx/plugins/DBJD-CR-PeakCSR/`, and a standard release package is generated in `bin/`.

### 🌐 Live Backend (`live-server`) Build & Admin Tool

```bash
# 1. Run server unit tests (including global chat signatures, rate limiting, highlight verification, and admin auth)
cd live-server
go test ./...

# 2. Cross-compile a Linux amd64 single binary for VPS deployment
CGO_ENABLED=0 GOOS=linux GOARCH=amd64 go build -ldflags="-s -w" -o pcsr-live ./cmd/pcsr-live
```

VPS deployment notes (full guide in [`live-server/README_DEPLOY.md`](live-server/README_DEPLOY.md)):

- Configure `PCSR_ADMIN_TOKEN` in the systemd service (same as the Cloudflare Worker `ADMIN_TOKEN`) to authenticate the admin broadcast endpoint.
- In Caddy, proxy `handle /api/chat/*` to `127.0.0.1:8788` and place it **before** the general `/api/*` rule (which routes to Cloudflare Workers); otherwise WebSocket requests will be wrongly forwarded to Cloudflare.

Admins can broadcast to everyone from local PowerShell in 1 second (chat box + banner + sound):

```powershell
$env:PCSR_ADMIN_TOKEN = '<YOUR_ADMIN_TOKEN>'
.\tools\pcsr-admin.ps1 -Action broadcast -Title "Maintenance" -Message "Server restarts in 5 minutes for an update!"
# Add -NoSound for a silent broadcast without the vote start chime
```

### ✅ Pre-Submit Checks

Run `check.ps1` from the repo root to verify C# whitespace/indentation, C# style, `manifest.json` ↔ `PluginVersion.g.cs` version consistency, and cloud JS formatting/syntax (same script as CI):

```powershell
.\check.ps1          # Check only (exit code 0 = pass)
.\check.ps1 -Fix     # Auto-fix formatting issues
```

It internally sets `PcsrSkipGameRefs=true`, so it runs even on machines without PEAK installed. Use `-SkipWorker` to skip cloud checks or `-SkipVersion` to skip version checks.

## 🤝 Contributing

Contributions via [Issues](https://github.com/DBJD-CR/PeakCSR/issues) and [Pull Requests](https://github.com/DBJD-CR/PeakCSR/pulls) are warmly welcome!

- For new feature proposals, please open an Issue first to discuss the design.
- Before submitting a Pull Request, please make sure you have read and agreed to our [Contributing Guidelines](https://github.com/DBJD-CR/PeakCSR/blob/main/CONTRIBUTING.md).

## 📞 Contact Us

If you have any questions, suggestions, or bug reports regarding this mod, feel free to open a GitHub Issue or join our community group:

- **QQ Group**: `2158085874`
- **Group QR Code**:
  
  <img width="281" alt="QQ Group QR Code" src="https://github.com/user-attachments/assets/b318fcd4-7309-460e-bde0-2b2e21b38fa8" />

---

## 📄 License, Third-Party Notices & Acknowledgements

- **License**: This project is licensed under the `GNU Affero General Public License v3.0 (AGPL-3.0)`.
- This mod is free of charge—do not repackage or sell it. Do not use this mod or any of its assets for any commercial purposes.
- **Third-Party Notices**:
  - Country flag bitmaps embedded in the leaderboard and profile cards are sourced from [Twemoji](https://github.com/twitter/twemoji) (graphics licensed under CC-BY 4.0). See [THIRD_PARTY_NOTICES.md](https://github.com/DBJD-CR/PeakCSR/blob/main/docs/THIRD_PARTY_NOTICES.md) for full attribution and details.
  - Audio files under `assets/sfx/` are **not** covered by the open-source license above. They are sourced from *Minecraft (Java Edition)*, © `Mojang Synergies AB / Microsoft`, and are included solely for internal runtime playback within this mod; do not extract or use them for any other purpose.
  - Website display font [Darumadrop One](https://github.com/ManiackersDesign/darumadrop) © 2020 The Darumadrop Project Authors, designed by Maniackers Design, licensed under the SIL Open Font License 1.1. License text: [OFL.txt](https://github.com/DBJD-CR/PeakCSR/blob/main/website/assets/fonts/OFL.txt).
  - The item icon sprite sheet and status icons on the portal are sourced from PEAK's game assets; `shared/vanilla-items.json` (vanilla item prefab names) is derived from the game's runtime item database; `assets/tips/vanilla-tips.txt` contains mechanic tip texts researched from PEAK's gameplay code and polished by humans. All game-related data and text remain © Landfall and are used non-commercially only; **not** covered by the AGPL-3.0 license above.
  - Runtime dependency acknowledgements: [BepInEx](https://github.com/BepInEx/BepInEx) (LGPL-2.1), [Harmony / HarmonyX](https://github.com/pardeike/Harmony) (MIT), and Newtonsoft.Json (MIT, provided by the game runtime).
- **Special Thanks**:
  - Thanks to [@wuhuly](https://github.com/wuhuly) for reporting and testing a large number of bugs.
  - Huge thanks to **ThomasAusHH**, author of `PEAK RANKED`, for providing the community with an exceptional Live Race networking and native UI foundation.
  - Thanks to the **MCSR (Minecraft Speedrunning Ranked)** community for inspiring the design of PeakCSR.

## 📊 Repository Beats

![Alt](https://repobeats.axiom.co/api/embed/26e2fcfd01a2217dd9e94cf834fac4febe1cff87.svg "Repobeats analytics image")

## ⭐️ Star History

<a href="https://www.star-history.com/?repos=dbjd-cr%2Fpeakcsr&type=date&legend=top-left">
 <picture>
   <source media="(prefers-color-scheme: dark)" srcset="https://api.star-history.com/chart?repos=dbjd-cr/peakcsr&type=date&theme=dark&legend=top-left" />
   <source media="(prefers-color-scheme: light)" srcset="https://api.star-history.com/chart?repos=dbjd-cr/peakcsr&type=date&legend=top-left" />
   <img alt="Star History Chart" src="https://api.star-history.com/chart?repos=dbjd-cr/peakcsr&type=date&legend=top-left" />
 </picture>
</a>

---

PeakCSR is an independent add-on mod and is not affiliated with or endorsed by ThomasAusHH (author of PEAK RANKED) or Landfall. All credit for the underlying Live Race infrastructure belongs to ThomasAusHH.

All countdown, match event, and UI sounds in this mod are sourced from Minecraft (Java Edition), © Mojang Synergies AB / Microsoft.
They are used in this free, non-commercial fan work and remain the property of their respective rights holders.
This mod only redistributes them as-is for in-mod playback; no ownership is claimed.
If you are a rights holder and have concerns, please open an issue or contact me directly and I will address it promptly.
