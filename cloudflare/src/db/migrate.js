// D1 数据库自动初始化与增量迁移 (冷启动自检, 幂等且并发安全)
//
// 适用场景:
//   - 运维直接 wrangler deploy 发布新版 Worker, 无需手工在 D1 Console 粘贴 ALTER SQL
//   - 全新空库: 自动创建全套最新表与索引
//   - 任意历史版本旧库: 按表结构实况补齐缺表/缺列/复合主键重建/索引
//
// 性能与并发策略:
//   isolate 级缓存 _readyVersion: 检查通过后后续请求 0 次 D1 查询
//   同 isolate 并发冷启动: 共享 `_inFlight` Promise, 不重复执行
//   正常冷启动快速路径: 单条 SELECT 同时校验迁移版本与核心业务表完整性
//   多 isolate 并发迁移:
//       CREATE TABLE/INDEX 均带 IF NOT EXISTS, 天然幂等
//       ALTER TABLE ADD COLUMN 先查 pragma_table_info 缺失才执行, 并忽略并发 duplicate column name
//       player_pbs 主键重建放入单个原子 db.batch() 事务, 首条严格 INSERT 版本号作为主键卫兵,
//       确保并发竞争时只有一个事务能提交, 其余自动回滚, 绝不丢数据

const REQUIRED_TABLES = [
  "players",
  "match_reports",
  "settled_matches",
  "admin_audit",
  "player_pbs",
  "match_splits",
  "match_curves",
  "match_integrity",
  "presence",
  "presence_snapshots",
  "player_bans",
  "player_behavior",
  "behavior_events",
  "player_messages",
];

const MIGRATIONS_TABLE_DDL =
  "CREATE TABLE IF NOT EXISTS _schema_migrations (version INTEGER PRIMARY KEY, name TEXT NOT NULL, applied_at INTEGER NOT NULL)";

// 与 cloudflare/schema.sql 保持严格一致的最新建表语句
const BASE_TABLE_DDL = [
  MIGRATIONS_TABLE_DDL,
  "CREATE TABLE IF NOT EXISTS players (steam_id TEXT PRIMARY KEY, player_name TEXT NOT NULL, nickname TEXT NOT NULL DEFAULT '', nickname_updated_at INTEGER NOT NULL DEFAULT 0, elo INTEGER NOT NULL DEFAULT 1000, peak_elo INTEGER NOT NULL DEFAULT 1000, wins INTEGER NOT NULL DEFAULT 0, losses INTEGER NOT NULL DEFAULT 0, draws INTEGER NOT NULL DEFAULT 0, streak INTEGER NOT NULL DEFAULT 0, best_streak INTEGER NOT NULL DEFAULT 0, wins_all_peak INTEGER NOT NULL DEFAULT 0, losses_all_peak INTEGER NOT NULL DEFAULT 0, wins_hardcore INTEGER NOT NULL DEFAULT 0, losses_hardcore INTEGER NOT NULL DEFAULT 0, wins_sprint INTEGER NOT NULL DEFAULT 0, losses_sprint INTEGER NOT NULL DEFAULT 0, games_all_peak INTEGER NOT NULL DEFAULT 0, games_hardcore INTEGER NOT NULL DEFAULT 0, games_sprint INTEGER NOT NULL DEFAULT 0, favorite_map INTEGER NOT NULL DEFAULT -1, disliked_map INTEGER NOT NULL DEFAULT -1, favorite_ascent INTEGER NOT NULL DEFAULT -999, favorite_format INTEGER NOT NULL DEFAULT -1, country TEXT NOT NULL DEFAULT '', updated_at INTEGER NOT NULL)",
  "CREATE TABLE IF NOT EXISTS match_reports (invite_code TEXT NOT NULL, reporter_steam_id TEXT NOT NULL, opponent_steam_id TEXT NOT NULL, reporter_name TEXT NOT NULL, opponent_name TEXT NOT NULL, winner_steam_id TEXT NOT NULL, seed INTEGER NOT NULL, level_index INTEGER NOT NULL, ascent INTEGER NOT NULL, format INTEGER NOT NULL, playstyle INTEGER NOT NULL DEFAULT 0, route INTEGER NOT NULL DEFAULT 0, seed_type INTEGER NOT NULL DEFAULT -1, biome_code TEXT NOT NULL DEFAULT '', end_reason TEXT NOT NULL DEFAULT '', segment_weights TEXT NOT NULL DEFAULT '', duration_ms INTEGER NOT NULL, match_start_at INTEGER NOT NULL DEFAULT 0, match_elapsed_ms INTEGER NOT NULL DEFAULT 0, signature TEXT NOT NULL, reporter_progress REAL NOT NULL DEFAULT 0, opponent_progress REAL NOT NULL DEFAULT 0, reporter_entered_nadir INTEGER NOT NULL DEFAULT 0, opponent_entered_nadir INTEGER NOT NULL DEFAULT 0, reporter_splits TEXT NOT NULL DEFAULT '', opponent_splits TEXT NOT NULL DEFAULT '', reporter_curve TEXT NOT NULL DEFAULT '', opponent_curve TEXT NOT NULL DEFAULT '', reporter_events TEXT NOT NULL DEFAULT '', opponent_events TEXT NOT NULL DEFAULT '', reporter_aff_stats TEXT NOT NULL DEFAULT '', opponent_aff_stats TEXT NOT NULL DEFAULT '', is_void INTEGER NOT NULL DEFAULT 0, created_at INTEGER NOT NULL, PRIMARY KEY (invite_code, reporter_steam_id, seed))",
  "CREATE TABLE IF NOT EXISTS settled_matches (match_key TEXT PRIMARY KEY, invite_code TEXT NOT NULL, seed INTEGER NOT NULL, winner_steam_id TEXT NOT NULL, loser_steam_id TEXT NOT NULL, winner_delta INTEGER NOT NULL, loser_delta INTEGER NOT NULL, win_elo_before INTEGER NOT NULL DEFAULT 0, win_elo_after INTEGER NOT NULL DEFAULT 0, lose_elo_before INTEGER NOT NULL DEFAULT 0, lose_elo_after INTEGER NOT NULL DEFAULT 0, win_streak_before INTEGER, lose_streak_before INTEGER, win_best_streak_before INTEGER, level_index INTEGER NOT NULL DEFAULT 0, ascent INTEGER NOT NULL DEFAULT 0, format INTEGER NOT NULL DEFAULT 0, playstyle INTEGER NOT NULL DEFAULT 0, route INTEGER NOT NULL DEFAULT 0, seed_type INTEGER NOT NULL DEFAULT -1, biome_code TEXT NOT NULL DEFAULT '', end_reason TEXT NOT NULL DEFAULT '', segment_weights TEXT NOT NULL DEFAULT '', duration_ms INTEGER NOT NULL DEFAULT 0, winner_progress REAL NOT NULL DEFAULT 0, loser_progress REAL NOT NULL DEFAULT 0, winner_entered_nadir INTEGER NOT NULL DEFAULT 0, loser_entered_nadir INTEGER NOT NULL DEFAULT 0, verify_method TEXT NOT NULL, is_void INTEGER NOT NULL DEFAULT 0, settled_at INTEGER NOT NULL, match_start_at INTEGER NOT NULL DEFAULT 0, is_private_room INTEGER NOT NULL DEFAULT 0)",
  "CREATE TABLE IF NOT EXISTS admin_audit (id INTEGER PRIMARY KEY AUTOINCREMENT, action TEXT NOT NULL, payload TEXT NOT NULL, note TEXT NOT NULL DEFAULT '', created_at INTEGER NOT NULL)",
  "CREATE TABLE IF NOT EXISTS player_pbs (steam_id TEXT NOT NULL, category INTEGER NOT NULL, sub_key INTEGER NOT NULL, playstyle INTEGER NOT NULL DEFAULT 0, time_ms INTEGER NOT NULL, level_index INTEGER NOT NULL DEFAULT 0, seed INTEGER NOT NULL DEFAULT 0, ascent INTEGER NOT NULL DEFAULT 0, format INTEGER NOT NULL DEFAULT 0, achieved_at INTEGER NOT NULL, finishes INTEGER NOT NULL DEFAULT 0, total_ms INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (steam_id, category, sub_key, playstyle))",
  "CREATE TABLE IF NOT EXISTS match_splits (match_key TEXT PRIMARY KEY, winner_splits TEXT NOT NULL DEFAULT '[]', loser_splits TEXT NOT NULL DEFAULT '[]', version INTEGER NOT NULL DEFAULT 1, updated_at INTEGER NOT NULL DEFAULT 0)",
  "CREATE TABLE IF NOT EXISTS match_curves (match_key TEXT PRIMARY KEY, winner_curve TEXT NOT NULL DEFAULT '', loser_curve TEXT NOT NULL DEFAULT '', winner_events TEXT NOT NULL DEFAULT '', loser_events TEXT NOT NULL DEFAULT '', winner_aff_stats TEXT NOT NULL DEFAULT '', loser_aff_stats TEXT NOT NULL DEFAULT '', updated_at INTEGER NOT NULL DEFAULT 0)",
  "CREATE TABLE IF NOT EXISTS match_integrity (match_key TEXT NOT NULL, submitter_steam_id TEXT NOT NULL, value_version INTEGER NOT NULL DEFAULT 1, game_elapsed_ms INTEGER NOT NULL DEFAULT 0, real_elapsed_ms INTEGER NOT NULL DEFAULT 0, clock_ratio REAL NOT NULL DEFAULT 1.0, sample_count INTEGER NOT NULL DEFAULT 0, flagged_ticks INTEGER NOT NULL DEFAULT 0, total_ticks INTEGER NOT NULL DEFAULT 0, teleport_ticks INTEGER NOT NULL DEFAULT 0, flight_ticks INTEGER NOT NULL DEFAULT 0, kinematic_ticks INTEGER NOT NULL DEFAULT 0, speed_impossible_ticks INTEGER NOT NULL DEFAULT 0, stamina_no_drain_ticks INTEGER NOT NULL DEFAULT 0, stamina_over_max_ticks INTEGER NOT NULL DEFAULT 0, time_scale_ticks INTEGER NOT NULL DEFAULT 0, clock_mismatch_ticks INTEGER NOT NULL DEFAULT 0, force_win_events INTEGER NOT NULL DEFAULT 0, warp_events INTEGER NOT NULL DEFAULT 0, console_events INTEGER NOT NULL DEFAULT 0, console_samples TEXT NOT NULL DEFAULT '', census_hash TEXT NOT NULL DEFAULT '', census_count INTEGER NOT NULL DEFAULT 0, missing_anchors INTEGER NOT NULL DEFAULT 0, exploit_kinds TEXT NOT NULL DEFAULT '', suspicious INTEGER NOT NULL DEFAULT 0, blocking INTEGER NOT NULL DEFAULT 0, reason TEXT NOT NULL DEFAULT '', created_at INTEGER NOT NULL, PRIMARY KEY (match_key, submitter_steam_id))",
  "CREATE TABLE IF NOT EXISTS presence (steam_id TEXT PRIMARY KEY, format INTEGER NOT NULL DEFAULT -1, ascent INTEGER NOT NULL DEFAULT -99, playstyle INTEGER NOT NULL DEFAULT 0, phase TEXT NOT NULL DEFAULT 'queued', room_code TEXT NOT NULL DEFAULT '', client_ver TEXT NOT NULL DEFAULT '', first_seen INTEGER NOT NULL, last_seen INTEGER NOT NULL)",
  "CREATE TABLE IF NOT EXISTS presence_snapshots (bucket_at INTEGER PRIMARY KEY, online INTEGER NOT NULL DEFAULT 0, waiting INTEGER NOT NULL DEFAULT 0, active INTEGER NOT NULL DEFAULT 0, detail TEXT NOT NULL DEFAULT '{}')",
  "CREATE TABLE IF NOT EXISTS player_bans (steam_id TEXT PRIMARY KEY, banned INTEGER NOT NULL DEFAULT 0, until_at INTEGER NOT NULL DEFAULT 0, reason TEXT NOT NULL DEFAULT '', created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL)",
  "CREATE TABLE IF NOT EXISTS player_behavior (steam_id TEXT PRIMARY KEY, marked INTEGER NOT NULL DEFAULT 0, cooldown_stage INTEGER NOT NULL DEFAULT 0, cooldown_until INTEGER NOT NULL DEFAULT 0, strikes_in_cycle INTEGER NOT NULL DEFAULT 0, warnings INTEGER NOT NULL DEFAULT 0, last_event_at INTEGER NOT NULL DEFAULT 0, updated_at INTEGER NOT NULL)",
  "CREATE TABLE IF NOT EXISTS behavior_events (id INTEGER PRIMARY KEY AUTOINCREMENT, reporter_steam_id TEXT NOT NULL, subject_steam_id TEXT NOT NULL, kind TEXT NOT NULL, match_key TEXT NOT NULL DEFAULT '', gap REAL NOT NULL DEFAULT 0, opponent_progress REAL NOT NULL DEFAULT 0, trailing INTEGER NOT NULL DEFAULT 0, malicious INTEGER NOT NULL DEFAULT 0, created_at INTEGER NOT NULL)",
  "CREATE TABLE IF NOT EXISTS player_messages (id TEXT PRIMARY KEY, steam_id TEXT NOT NULL, title TEXT NOT NULL, body TEXT NOT NULL, type TEXT NOT NULL DEFAULT 'SYSTEM', markdown INTEGER NOT NULL DEFAULT 0, created_at INTEGER NOT NULL, expires_at INTEGER NOT NULL DEFAULT 0, created_by TEXT NOT NULL DEFAULT 'admin')",
];

// 全量索引 (所有迁移完成后统一保证存在; idx_pbs_board 依赖 player_pbs.playstyle 列)
const ALL_INDEX_DDL = [
  "CREATE INDEX IF NOT EXISTS idx_players_elo ON players(elo DESC)",
  "CREATE UNIQUE INDEX IF NOT EXISTS idx_players_nickname ON players(nickname COLLATE NOCASE) WHERE nickname <> ''",
  "CREATE INDEX IF NOT EXISTS idx_settled_winner ON settled_matches(winner_steam_id, settled_at DESC)",
  "CREATE INDEX IF NOT EXISTS idx_settled_loser ON settled_matches(loser_steam_id, settled_at DESC)",
  "CREATE INDEX IF NOT EXISTS idx_settled_invite ON settled_matches(invite_code)",
  "CREATE INDEX IF NOT EXISTS idx_settled_verify ON settled_matches(verify_method, settled_at DESC)",
  "CREATE INDEX IF NOT EXISTS idx_settled_at ON settled_matches(settled_at DESC)",
  "CREATE INDEX IF NOT EXISTS idx_settled_seed ON settled_matches(seed)",
  "CREATE INDEX IF NOT EXISTS idx_reports_key ON match_reports(invite_code, seed, created_at)",
  "CREATE INDEX IF NOT EXISTS idx_reports_reporter ON match_reports(reporter_steam_id, created_at DESC)",
  "CREATE INDEX IF NOT EXISTS idx_reports_opponent ON match_reports(opponent_steam_id, created_at DESC)",
  "CREATE INDEX IF NOT EXISTS idx_pbs_steam ON player_pbs(steam_id)",
  "CREATE INDEX IF NOT EXISTS idx_pbs_board ON player_pbs(category, sub_key, playstyle, time_ms)",
  "CREATE INDEX IF NOT EXISTS idx_integrity_suspicious ON match_integrity(suspicious, created_at DESC)",
  "CREATE INDEX IF NOT EXISTS idx_integrity_submitter ON match_integrity(submitter_steam_id, created_at DESC)",
  "CREATE INDEX IF NOT EXISTS idx_integrity_exploit ON match_integrity(exploit_kinds) WHERE exploit_kinds <> ''",
  "CREATE INDEX IF NOT EXISTS idx_presence_last_seen ON presence(last_seen DESC)",
  "CREATE INDEX IF NOT EXISTS idx_presence_phase ON presence(phase, last_seen)",
  "CREATE INDEX IF NOT EXISTS idx_presence_snapshots_at ON presence_snapshots(bucket_at DESC)",
  "CREATE INDEX IF NOT EXISTS idx_behavior_subject ON behavior_events(subject_steam_id, created_at DESC)",
  "CREATE INDEX IF NOT EXISTS idx_behavior_trailing ON behavior_events(trailing, created_at DESC)",
  "CREATE INDEX IF NOT EXISTS idx_behavior_malicious ON behavior_events(malicious, created_at DESC)",
  "CREATE INDEX IF NOT EXISTS idx_messages_steam ON player_messages(steam_id, created_at DESC)",
];

// 历史增量迁移列表 (未来新增列/改表直接按递增版本号往后追加)
const MIGRATIONS = [
  {
    version: 1,
    name: "legacy_columns",
    async up(db) {
      await ensureColumns(db, "players", [
        { name: "nickname", def: "nickname TEXT NOT NULL DEFAULT ''" },
        { name: "nickname_updated_at", def: "nickname_updated_at INTEGER NOT NULL DEFAULT 0" },
        { name: "best_streak", def: "best_streak INTEGER NOT NULL DEFAULT 0" },
        { name: "disliked_map", def: "disliked_map INTEGER NOT NULL DEFAULT -1" },
        { name: "country", def: "country TEXT NOT NULL DEFAULT ''" },
      ]);
      await ensureColumns(db, "match_reports", [
        { name: "route", def: "route INTEGER NOT NULL DEFAULT 0" },
        { name: "reporter_progress", def: "reporter_progress REAL NOT NULL DEFAULT 0" },
        { name: "opponent_progress", def: "opponent_progress REAL NOT NULL DEFAULT 0" },
        { name: "reporter_splits", def: "reporter_splits TEXT NOT NULL DEFAULT ''" },
        { name: "is_void", def: "is_void INTEGER NOT NULL DEFAULT 0" },
      ]);
      await ensureColumns(db, "settled_matches", [
        { name: "win_streak_before", def: "win_streak_before INTEGER" },
        { name: "lose_streak_before", def: "lose_streak_before INTEGER" },
        { name: "win_best_streak_before", def: "win_best_streak_before INTEGER" },
        { name: "route", def: "route INTEGER NOT NULL DEFAULT 0" },
        { name: "winner_progress", def: "winner_progress REAL NOT NULL DEFAULT 0" },
        { name: "loser_progress", def: "loser_progress REAL NOT NULL DEFAULT 0" },
        { name: "is_private_room", def: "is_private_room INTEGER NOT NULL DEFAULT 0" },
      ]);
      await ensureColumns(db, "player_pbs", [
        { name: "finishes", def: "finishes INTEGER NOT NULL DEFAULT 0" },
        { name: "total_ms", def: "total_ms INTEGER NOT NULL DEFAULT 0" },
      ]);
    },
  },
  {
    version: 2,
    name: "player_pbs_playstyle_pk",
    // 该迁移自带原子版本号写入 (作为并发卫兵), 无需外层重复记录
    recordsSelf: true,
    async up(db, now) {
      const cols = await getTableColumns(db, "player_pbs");
      const playstyleCol = cols.find(function (c) {
        return c.name === "playstyle";
      });
      // 新库或已手动重建过的旧库: 主键里已包含 playstyle, 跳过重建直接补记版本
      if (playstyleCol && Number(playstyleCol.pk) > 0) {
        await recordMigration(db, 2, "player_pbs_playstyle_pk", now);
        return;
      }

      const selectPlaystyle = playstyleCol ? "COALESCE(playstyle, 0)" : "0";
      const guardSql = "INSERT INTO _schema_migrations (version, name, applied_at) VALUES (?, ?, ?)";
      try {
        await db.batch([
          // 主键卫兵: 不带 OR IGNORE, 并发冷启动时只允许一个事务提交, 其余自动回滚
          db.prepare(guardSql).bind(2, "player_pbs_playstyle_pk", now),
          db.prepare("DROP TABLE IF EXISTS player_pbs_new"),
          db.prepare(
            "CREATE TABLE player_pbs_new (steam_id TEXT NOT NULL, category INTEGER NOT NULL, sub_key INTEGER NOT NULL, playstyle INTEGER NOT NULL DEFAULT 0, time_ms INTEGER NOT NULL, level_index INTEGER NOT NULL DEFAULT 0, seed INTEGER NOT NULL DEFAULT 0, ascent INTEGER NOT NULL DEFAULT 0, format INTEGER NOT NULL DEFAULT 0, achieved_at INTEGER NOT NULL, finishes INTEGER NOT NULL DEFAULT 0, total_ms INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (steam_id, category, sub_key, playstyle))",
          ),
          db.prepare(
            `INSERT INTO player_pbs_new (steam_id, category, sub_key, playstyle, time_ms, level_index, seed, ascent, format, achieved_at, finishes, total_ms)
             SELECT steam_id, category, sub_key, ${selectPlaystyle}, time_ms, level_index, seed, ascent, format, achieved_at, finishes, total_ms FROM player_pbs`,
          ),
          db.prepare("DROP TABLE player_pbs"),
          db.prepare("ALTER TABLE player_pbs_new RENAME TO player_pbs"),
          db.prepare("CREATE INDEX IF NOT EXISTS idx_pbs_steam ON player_pbs(steam_id)"),
          db.prepare("CREATE INDEX IF NOT EXISTS idx_pbs_board ON player_pbs(category, sub_key, playstyle, time_ms)"),
        ]);
      } catch (err) {
        if (isUniqueConstraintError(err)) {
          // 另一个并发 isolate 抢先提交了 v2: 复查表结构已更新后再放行
          const after = await getTableColumns(db, "player_pbs");
          const ok = after.some(function (c) {
            return c.name === "playstyle" && Number(c.pk) > 0;
          });
          if (ok) return;
        }
        throw err;
      }
    },
  },
  {
    version: 3,
    name: "playstyle_seed_type_nadir_columns",
    async up(db) {
      await ensureColumns(db, "match_reports", [
        { name: "playstyle", def: "playstyle INTEGER NOT NULL DEFAULT 0" },
        { name: "seed_type", def: "seed_type INTEGER NOT NULL DEFAULT -1" },
        { name: "reporter_entered_nadir", def: "reporter_entered_nadir INTEGER NOT NULL DEFAULT 0" },
        { name: "opponent_entered_nadir", def: "opponent_entered_nadir INTEGER NOT NULL DEFAULT 0" },
      ]);
      await ensureColumns(db, "settled_matches", [
        { name: "playstyle", def: "playstyle INTEGER NOT NULL DEFAULT 0" },
        { name: "seed_type", def: "seed_type INTEGER NOT NULL DEFAULT -1" },
        { name: "winner_entered_nadir", def: "winner_entered_nadir INTEGER NOT NULL DEFAULT 0" },
        { name: "loser_entered_nadir", def: "loser_entered_nadir INTEGER NOT NULL DEFAULT 0" },
      ]);
      await ensureColumns(db, "presence", [{ name: "playstyle", def: "playstyle INTEGER NOT NULL DEFAULT 0" }]);
    },
  },
  {
    version: 4,
    name: "match_reports_opponent_splits",
    async up(db) {
      await ensureColumns(db, "match_reports", [
        { name: "opponent_splits", def: "opponent_splits TEXT NOT NULL DEFAULT ''" },
      ]);
    },
  },
  {
    version: 5,
    name: "match_biome_reason_anchor_weights",
    async up(db) {
      await ensureColumns(db, "match_reports", [
        { name: "biome_code", def: "biome_code TEXT NOT NULL DEFAULT ''" },
        { name: "end_reason", def: "end_reason TEXT NOT NULL DEFAULT ''" },
        { name: "segment_weights", def: "segment_weights TEXT NOT NULL DEFAULT ''" },
      ]);
      await ensureColumns(db, "settled_matches", [
        { name: "biome_code", def: "biome_code TEXT NOT NULL DEFAULT ''" },
        { name: "end_reason", def: "end_reason TEXT NOT NULL DEFAULT ''" },
        { name: "segment_weights", def: "segment_weights TEXT NOT NULL DEFAULT ''" },
      ]);
    },
  },
  {
    version: 6,
    name: "match_climb_curves",
    async up(db) {
      // match_curves 表由 BASE_TABLE_DDL 的 IF NOT EXISTS 保证; 这里只补战报行的两列曲线
      await ensureColumns(db, "match_reports", [
        { name: "reporter_curve", def: "reporter_curve TEXT NOT NULL DEFAULT ''" },
        { name: "opponent_curve", def: "opponent_curve TEXT NOT NULL DEFAULT ''" },
      ]);
    },
  },
  {
    version: 7,
    name: "match_climb_curve_events",
    async up(db) {
      await ensureColumns(db, "match_reports", [
        { name: "reporter_events", def: "reporter_events TEXT NOT NULL DEFAULT ''" },
        { name: "opponent_events", def: "opponent_events TEXT NOT NULL DEFAULT ''" },
      ]);
      await ensureColumns(db, "match_curves", [
        { name: "winner_events", def: "winner_events TEXT NOT NULL DEFAULT ''" },
        { name: "loser_events", def: "loser_events TEXT NOT NULL DEFAULT ''" },
      ]);
    },
  },
  {
    version: 8,
    name: "match_affliction_stats",
    async up(db) {
      await ensureColumns(db, "match_reports", [
        { name: "reporter_aff_stats", def: "reporter_aff_stats TEXT NOT NULL DEFAULT ''" },
        { name: "opponent_aff_stats", def: "opponent_aff_stats TEXT NOT NULL DEFAULT ''" },
      ]);
      await ensureColumns(db, "match_curves", [
        { name: "winner_aff_stats", def: "winner_aff_stats TEXT NOT NULL DEFAULT ''" },
        { name: "loser_aff_stats", def: "loser_aff_stats TEXT NOT NULL DEFAULT ''" },
      ]);
    },
  },
  {
    version: 9,
    name: "heal_summit_progress_duration",
    async up(db) {
      // 历史脏行修复: 败方迟到上报把赛中观测到的胜方进度 (0.99x) 写进了 settled_matches,
      // 导致已登顶的胜方被误判为未完赛, duration_ms 被丢弃成 0。
      // 胜方本人上报过登顶 (reporter_progress >= 0.999) 的局, 补回进度与完赛用时。
      await db
        .prepare(
          `UPDATE settled_matches
              SET winner_progress = CASE
                    WHEN winner_progress < 0.999 THEN (
                      SELECT MAX(r.reporter_progress) FROM match_reports r
                       WHERE r.invite_code = settled_matches.invite_code
                         AND r.seed = settled_matches.seed
                         AND r.reporter_steam_id = settled_matches.winner_steam_id
                         AND r.is_void = 0
                    )
                    ELSE winner_progress
                  END,
                  duration_ms = CASE
                    WHEN COALESCE(duration_ms, 0) <= 0 THEN COALESCE((
                      SELECT MAX(r.duration_ms) FROM match_reports r
                       WHERE r.invite_code = settled_matches.invite_code
                         AND r.seed = settled_matches.seed
                         AND r.reporter_steam_id = settled_matches.winner_steam_id
                         AND r.is_void = 0
                    ), 0)
                    ELSE duration_ms
                  END,
                  end_reason = 'summit'
            WHERE is_void = 0
              AND (winner_progress < 0.999 OR COALESCE(duration_ms, 0) <= 0)
              AND EXISTS (
                SELECT 1 FROM match_reports r
                 WHERE r.invite_code = settled_matches.invite_code
                   AND r.seed = settled_matches.seed
                   AND r.reporter_steam_id = settled_matches.winner_steam_id
                   AND r.is_void = 0
                   AND r.reporter_progress >= 0.999
              )`,
        )
        .run();
    },
  },
  {
    version: 10,
    name: "repair_sprint_two_biome_pbs",
    async up(db) {
      // 单群系路线 4 (火山+熔炉 / 雾沼+城塞) 连续两段:
      // 历史客户端把整局用时合并记到了第一段的冲刺 PB, 第二段永远没有成绩。
      // 用已落库的胜方分段重建这 4 个群系的冲刺 PB 与平均原料。
      const { results } = await db
        .prepare(
          `SELECT s.winner_steam_id AS steam_id, s.playstyle, s.level_index, s.seed, s.ascent, s.settled_at,
                  sp.winner_splits
             FROM settled_matches s
             JOIN match_splits sp ON sp.match_key = s.match_key
            WHERE s.is_void = 0 AND s.format = 2 AND s.route >= 4
              AND s.winner_progress >= 0.999 AND s.duration_ms > 0`,
        )
        .all();
      const BIOME_BY_SPLIT_KEY = { CALDERA: 5, "THE KILN": 6, GLOOM: 7, "THE CITADEL": 8 };
      const agg = new Map();
      for (const row of results || []) {
        let splits = [];
        try {
          splits = JSON.parse(String(row.winner_splits || "[]"));
        } catch {
          continue;
        }
        if (!Array.isArray(splits) || splits.length < 2) continue;
        const steamId = String(row.steam_id || "");
        if (!steamId) continue;
        const playstyle = Number(row.playstyle) || 0;
        let prevCum = 0;
        for (const it of splits) {
          const key = String((it && it.key) || "")
            .trim()
            .toUpperCase();
          const biome = BIOME_BY_SPLIT_KEY[key];
          if (biome === undefined) continue;
          const cum = parseInt(it.cumMs, 10) || 0;
          if (cum <= prevCum) continue;
          const seg = cum - prevCum;
          prevCum = cum;
          if (seg <= 0) continue;
          const mapKey = `${steamId}|${playstyle}|${biome}`;
          let cur = agg.get(mapKey);
          if (!cur) {
            cur = {
              steamId,
              playstyle,
              biome,
              bestMs: seg,
              achievedAt: Number(row.settled_at) || 0,
              levelIndex: Number(row.level_index) || 0,
              seed: Number(row.seed) || 0,
              ascent: Number(row.ascent) || 0,
              finishes: 0,
              totalMs: 0,
            };
            agg.set(mapKey, cur);
          } else if (seg < cur.bestMs) {
            cur.bestMs = seg;
            cur.achievedAt = Number(row.settled_at) || 0;
            cur.levelIndex = Number(row.level_index) || 0;
            cur.seed = Number(row.seed) || 0;
            cur.ascent = Number(row.ascent) || 0;
          }
          cur.finishes += 1;
          cur.totalMs += seg;
        }
      }
      const stmts = [];
      for (const t of agg.values()) {
        stmts.push(
          db
            .prepare(
              `INSERT INTO player_pbs
                 (steam_id, category, sub_key, playstyle, time_ms, level_index, seed, ascent, format, achieved_at, finishes, total_ms)
               VALUES (?, 2, ?, ?, ?, ?, ?, ?, 2, ?, ?, ?)
               ON CONFLICT(steam_id, category, sub_key, playstyle) DO UPDATE SET
                 time_ms = CASE WHEN excluded.time_ms < player_pbs.time_ms THEN excluded.time_ms ELSE player_pbs.time_ms END,
                 level_index = CASE WHEN excluded.time_ms < player_pbs.time_ms THEN excluded.level_index ELSE player_pbs.level_index END,
                 seed = CASE WHEN excluded.time_ms < player_pbs.time_ms THEN excluded.seed ELSE player_pbs.seed END,
                 ascent = CASE WHEN excluded.time_ms < player_pbs.time_ms THEN excluded.ascent ELSE player_pbs.ascent END,
                 format = 2,
                 achieved_at = CASE WHEN excluded.time_ms < player_pbs.time_ms THEN excluded.achieved_at ELSE player_pbs.achieved_at END,
                 finishes = excluded.finishes,
                 total_ms = excluded.total_ms`,
            )
            .bind(
              t.steamId,
              t.biome,
              t.playstyle,
              t.bestMs,
              t.levelIndex,
              t.seed,
              t.ascent,
              t.achievedAt,
              t.finishes,
              t.totalMs,
            ),
        );
      }
      for (let i = 0; i < stmts.length; i += 100) {
        await db.batch(stmts.slice(i, i + 100));
      }
    },
  },
  {
    version: 11,
    name: "player_messages",
    async up(db) {
      await db
        .prepare(
          "CREATE TABLE IF NOT EXISTS player_messages (id TEXT PRIMARY KEY, steam_id TEXT NOT NULL, title TEXT NOT NULL, body TEXT NOT NULL, type TEXT NOT NULL DEFAULT 'SYSTEM', markdown INTEGER NOT NULL DEFAULT 0, created_at INTEGER NOT NULL, expires_at INTEGER NOT NULL DEFAULT 0, created_by TEXT NOT NULL DEFAULT 'admin')",
        )
        .run();
      await db
        .prepare("CREATE INDEX IF NOT EXISTS idx_messages_steam ON player_messages(steam_id, created_at DESC)")
        .run();
    },
  },
  {
    version: 12,
    name: "match_start_at_columns",
    async up(db) {
      await ensureColumns(db, "match_reports", [
        { name: "match_start_at", def: "match_start_at INTEGER NOT NULL DEFAULT 0" },
        { name: "match_elapsed_ms", def: "match_elapsed_ms INTEGER NOT NULL DEFAULT 0" },
      ]);
      await ensureColumns(db, "settled_matches", [
        { name: "match_start_at", def: "match_start_at INTEGER NOT NULL DEFAULT 0" },
      ]);
    },
  },
  {
    version: 13,
    name: "normalize_summit_winner_progress",
    async up(db) {
      // 已确认完赛 (duration_ms > 0) 的非作废对局, 胜方进度统一归一为 1.0
      // 清理旧版因败方观测上报 (0.99x) 或赛中峰值落库造成的 99% 脏数据
      await db
        .prepare(
          `UPDATE settled_matches
              SET winner_progress = 1.0
            WHERE is_void = 0
              AND COALESCE(duration_ms, 0) > 0
              AND winner_progress <> 1.0`,
        )
        .run();
    },
  },
  {
    version: 14,
    name: "integrity_console_samples",
    async up(db) {
      await ensureColumns(db, "match_integrity", [
        { name: "console_samples", def: "console_samples TEXT NOT NULL DEFAULT ''" },
      ]);
    },
  },
  {
    version: 15,
    name: "settled_seed_index",
    async up(db) {
      await db
        .prepare("CREATE INDEX IF NOT EXISTS idx_settled_seed ON settled_matches(seed)")
        .run();
    },
  },
];

export const LATEST_SCHEMA_VERSION = MIGRATIONS[MIGRATIONS.length - 1].version;

let _readyVersion = 0;
let _inFlight = null;

// 仅供测试切换 DB 实例时重置 isolate 级缓存
export function resetSchemaCache() {
  _readyVersion = 0;
  _inFlight = null;
}

export async function ensureSchema(db) {
  if (!db) return;
  if (_readyVersion >= LATEST_SCHEMA_VERSION) return;
  if (_inFlight) {
    await _inFlight;
    return;
  }

  _inFlight = runMigrations(db)
    .then(function () {
      _readyVersion = LATEST_SCHEMA_VERSION;
    })
    .finally(function () {
      _inFlight = null;
    });

  await _inFlight;
}

async function runMigrations(db) {
  // 快速路径: 已升级完毕的库在冷启动时只花 1 次轻量查询
  if (await isAlreadyUpToDate(db)) {
    return;
  }

  // 1. 补齐缺失的基础表 (新库直接拿到最新表结构; 旧库保留原表)
  await db.batch(
    BASE_TABLE_DDL.map(function (sql) {
      return db.prepare(sql);
    }),
  );

  // 2. 读取已执行的迁移版本集合
  const applied = await loadAppliedVersions(db);
  const now = Date.now();

  // 3. 按版本号顺序执行未应用的增量迁移
  for (let i = 0; i < MIGRATIONS.length; i++) {
    const m = MIGRATIONS[i];
    if (applied.has(m.version)) continue;
    await m.up(db, now);
    if (!m.recordsSelf) {
      await recordMigration(db, m.version, m.name, now);
    }
    console.log(`[migrate] 已应用数据库迁移 v${m.version} (${m.name})`);
  }

  // 4. 兜底补齐全部索引 (覆盖测试期手工 DROP 业务表后的自愈场景)
  await db.batch(
    ALL_INDEX_DDL.map(function (sql) {
      return db.prepare(sql);
    }),
  );
}

async function isAlreadyUpToDate(db) {
  try {
    const tableList = REQUIRED_TABLES.map(function (t) {
      return `'${t}'`;
    }).join(", ");
    const row = await db
      .prepare(
        `SELECT
           (SELECT MAX(version) FROM _schema_migrations) AS v,
           (SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name IN (${tableList})) AS tables_count`,
      )
      .first();
    return !!(row && Number(row.v) >= LATEST_SCHEMA_VERSION && Number(row.tables_count) === REQUIRED_TABLES.length);
  } catch (err) {
    // 首次部署还没有 _schema_migrations 表时会走到这里
    if (isNoSuchTableError(err)) return false;
    throw err;
  }
}

async function loadAppliedVersions(db) {
  const res = await db.prepare("SELECT version FROM _schema_migrations").all();
  const rows = (res && res.results) || [];
  const set = new Set();
  for (let i = 0; i < rows.length; i++) {
    set.add(Number(rows[i].version));
  }
  return set;
}

async function recordMigration(db, version, name, now) {
  await db
    .prepare("INSERT OR IGNORE INTO _schema_migrations (version, name, applied_at) VALUES (?, ?, ?)")
    .bind(version, name, now)
    .run();
}

async function getTableColumns(db, tableName) {
  // 表名均为本文件常量白名单, 不接受外部输入
  const res = await db.prepare(`SELECT name, pk FROM pragma_table_info('${tableName}')`).all();
  return (res && res.results) || [];
}

async function ensureColumns(db, tableName, columns) {
  const existing = await getTableColumns(db, tableName);
  const names = new Set(
    existing.map(function (c) {
      return c.name;
    }),
  );
  for (let i = 0; i < columns.length; i++) {
    const col = columns[i];
    if (names.has(col.name)) continue;
    try {
      await db.prepare(`ALTER TABLE ${tableName} ADD COLUMN ${col.def}`).run();
    } catch (err) {
      // 多 isolate 并发冷启动时, 另一个实例可能刚刚加上了同一列
      if (isDuplicateColumnError(err)) continue;
      throw err;
    }
  }
}

function errorText(err) {
  const msg = err && err.message ? String(err.message) : String(err || "");
  const cause = err && err.cause && err.cause.message ? " " + String(err.cause.message) : "";
  return msg + cause;
}

function isNoSuchTableError(err) {
  return /no such table/i.test(errorText(err));
}

function isDuplicateColumnError(err) {
  return /duplicate column name/i.test(errorText(err));
}

function isUniqueConstraintError(err) {
  return /unique constraint|primary key/i.test(errorText(err));
}
