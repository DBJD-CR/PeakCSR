CREATE TABLE IF NOT EXISTS players (steam_id TEXT PRIMARY KEY, player_name TEXT NOT NULL, nickname TEXT NOT NULL DEFAULT '', nickname_updated_at INTEGER NOT NULL DEFAULT 0, elo INTEGER NOT NULL DEFAULT 1000, peak_elo INTEGER NOT NULL DEFAULT 1000, wins INTEGER NOT NULL DEFAULT 0, losses INTEGER NOT NULL DEFAULT 0, draws INTEGER NOT NULL DEFAULT 0, streak INTEGER NOT NULL DEFAULT 0, best_streak INTEGER NOT NULL DEFAULT 0, wins_all_peak INTEGER NOT NULL DEFAULT 0, losses_all_peak INTEGER NOT NULL DEFAULT 0, wins_hardcore INTEGER NOT NULL DEFAULT 0, losses_hardcore INTEGER NOT NULL DEFAULT 0, wins_sprint INTEGER NOT NULL DEFAULT 0, losses_sprint INTEGER NOT NULL DEFAULT 0, games_all_peak INTEGER NOT NULL DEFAULT 0, games_hardcore INTEGER NOT NULL DEFAULT 0, games_sprint INTEGER NOT NULL DEFAULT 0, favorite_map INTEGER NOT NULL DEFAULT -1, disliked_map INTEGER NOT NULL DEFAULT -1, favorite_ascent INTEGER NOT NULL DEFAULT -999, favorite_format INTEGER NOT NULL DEFAULT -1, country TEXT NOT NULL DEFAULT '', updated_at INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS match_reports (invite_code TEXT NOT NULL, reporter_steam_id TEXT NOT NULL, opponent_steam_id TEXT NOT NULL, reporter_name TEXT NOT NULL, opponent_name TEXT NOT NULL, winner_steam_id TEXT NOT NULL, seed INTEGER NOT NULL, level_index INTEGER NOT NULL, ascent INTEGER NOT NULL, format INTEGER NOT NULL, route INTEGER NOT NULL DEFAULT 0, duration_ms INTEGER NOT NULL, signature TEXT NOT NULL, reporter_progress REAL NOT NULL DEFAULT 0, opponent_progress REAL NOT NULL DEFAULT 0, reporter_splits TEXT NOT NULL DEFAULT '', is_void INTEGER NOT NULL DEFAULT 0, created_at INTEGER NOT NULL, PRIMARY KEY (invite_code, reporter_steam_id, seed));
CREATE TABLE IF NOT EXISTS settled_matches (match_key TEXT PRIMARY KEY, invite_code TEXT NOT NULL, seed INTEGER NOT NULL, winner_steam_id TEXT NOT NULL, loser_steam_id TEXT NOT NULL, winner_delta INTEGER NOT NULL, loser_delta INTEGER NOT NULL, win_elo_before INTEGER NOT NULL DEFAULT 0, win_elo_after INTEGER NOT NULL DEFAULT 0, lose_elo_before INTEGER NOT NULL DEFAULT 0, lose_elo_after INTEGER NOT NULL DEFAULT 0, win_streak_before INTEGER, lose_streak_before INTEGER, win_best_streak_before INTEGER, level_index INTEGER NOT NULL DEFAULT 0, ascent INTEGER NOT NULL DEFAULT 0, format INTEGER NOT NULL DEFAULT 0, route INTEGER NOT NULL DEFAULT 0, duration_ms INTEGER NOT NULL DEFAULT 0, winner_progress REAL NOT NULL DEFAULT 0, loser_progress REAL NOT NULL DEFAULT 0, verify_method TEXT NOT NULL, is_void INTEGER NOT NULL DEFAULT 0, settled_at INTEGER NOT NULL, is_private_room INTEGER NOT NULL DEFAULT 0);
CREATE TABLE IF NOT EXISTS admin_audit (id INTEGER PRIMARY KEY AUTOINCREMENT, action TEXT NOT NULL, payload TEXT NOT NULL, note TEXT NOT NULL DEFAULT '', created_at INTEGER NOT NULL);
CREATE INDEX IF NOT EXISTS idx_players_elo ON players(elo DESC);
CREATE UNIQUE INDEX IF NOT EXISTS idx_players_nickname ON players(nickname COLLATE NOCASE) WHERE nickname <> '';
CREATE INDEX IF NOT EXISTS idx_settled_winner ON settled_matches(winner_steam_id, settled_at DESC);
CREATE INDEX IF NOT EXISTS idx_settled_loser ON settled_matches(loser_steam_id, settled_at DESC);
CREATE INDEX IF NOT EXISTS idx_settled_invite ON settled_matches(invite_code);
CREATE INDEX IF NOT EXISTS idx_settled_verify ON settled_matches(verify_method, settled_at DESC);

CREATE INDEX IF NOT EXISTS idx_settled_at ON settled_matches(settled_at DESC);
CREATE INDEX IF NOT EXISTS idx_reports_key ON match_reports(invite_code, seed, created_at);

CREATE TABLE IF NOT EXISTS player_pbs (steam_id TEXT NOT NULL, category INTEGER NOT NULL, sub_key INTEGER NOT NULL, time_ms INTEGER NOT NULL, level_index INTEGER NOT NULL DEFAULT 0, seed INTEGER NOT NULL DEFAULT 0, ascent INTEGER NOT NULL DEFAULT 0, format INTEGER NOT NULL DEFAULT 0, achieved_at INTEGER NOT NULL, finishes INTEGER NOT NULL DEFAULT 0, total_ms INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (steam_id, category, sub_key));
CREATE INDEX IF NOT EXISTS idx_pbs_steam ON player_pbs(steam_id);

CREATE TABLE IF NOT EXISTS match_splits (match_key TEXT PRIMARY KEY, winner_splits TEXT NOT NULL DEFAULT '[]', loser_splits TEXT NOT NULL DEFAULT '[]', version INTEGER NOT NULL DEFAULT 1, updated_at INTEGER NOT NULL DEFAULT 0);

CREATE TABLE IF NOT EXISTS match_integrity (match_key TEXT NOT NULL, submitter_steam_id TEXT NOT NULL, value_version INTEGER NOT NULL DEFAULT 1, game_elapsed_ms INTEGER NOT NULL DEFAULT 0, real_elapsed_ms INTEGER NOT NULL DEFAULT 0, clock_ratio REAL NOT NULL DEFAULT 1.0, sample_count INTEGER NOT NULL DEFAULT 0, flagged_ticks INTEGER NOT NULL DEFAULT 0, total_ticks INTEGER NOT NULL DEFAULT 0, teleport_ticks INTEGER NOT NULL DEFAULT 0, flight_ticks INTEGER NOT NULL DEFAULT 0, kinematic_ticks INTEGER NOT NULL DEFAULT 0, speed_impossible_ticks INTEGER NOT NULL DEFAULT 0, stamina_no_drain_ticks INTEGER NOT NULL DEFAULT 0, stamina_over_max_ticks INTEGER NOT NULL DEFAULT 0, time_scale_ticks INTEGER NOT NULL DEFAULT 0, clock_mismatch_ticks INTEGER NOT NULL DEFAULT 0, force_win_events INTEGER NOT NULL DEFAULT 0, warp_events INTEGER NOT NULL DEFAULT 0, console_events INTEGER NOT NULL DEFAULT 0, census_hash TEXT NOT NULL DEFAULT '', census_count INTEGER NOT NULL DEFAULT 0, missing_anchors INTEGER NOT NULL DEFAULT 0, exploit_kinds TEXT NOT NULL DEFAULT '', suspicious INTEGER NOT NULL DEFAULT 0, blocking INTEGER NOT NULL DEFAULT 0, reason TEXT NOT NULL DEFAULT '', created_at INTEGER NOT NULL, PRIMARY KEY (match_key, submitter_steam_id));
CREATE INDEX IF NOT EXISTS idx_integrity_suspicious ON match_integrity(suspicious, created_at DESC);
CREATE INDEX IF NOT EXISTS idx_integrity_submitter ON match_integrity(submitter_steam_id, created_at DESC);
CREATE INDEX IF NOT EXISTS idx_integrity_exploit ON match_integrity(exploit_kinds) WHERE exploit_kinds <> '';

CREATE TABLE IF NOT EXISTS presence (steam_id TEXT PRIMARY KEY, format INTEGER NOT NULL DEFAULT -1, ascent INTEGER NOT NULL DEFAULT -99, phase TEXT NOT NULL DEFAULT 'queued', room_code TEXT NOT NULL DEFAULT '', client_ver TEXT NOT NULL DEFAULT '', first_seen INTEGER NOT NULL, last_seen INTEGER NOT NULL);
CREATE INDEX IF NOT EXISTS idx_presence_last_seen ON presence(last_seen DESC);
CREATE INDEX IF NOT EXISTS idx_presence_phase ON presence(phase, last_seen);

CREATE TABLE IF NOT EXISTS presence_snapshots (bucket_at INTEGER PRIMARY KEY, online INTEGER NOT NULL DEFAULT 0, waiting INTEGER NOT NULL DEFAULT 0, active INTEGER NOT NULL DEFAULT 0, detail TEXT NOT NULL DEFAULT '{}');
CREATE INDEX IF NOT EXISTS idx_presence_snapshots_at ON presence_snapshots(bucket_at DESC);

-- 旧库升级: player_pbs 补平均用时原料列 (完赛次数 + 累计用时, 均值现算)
-- ALTER TABLE player_pbs ADD COLUMN finishes INTEGER NOT NULL DEFAULT 0;
-- ALTER TABLE player_pbs ADD COLUMN total_ms INTEGER NOT NULL DEFAULT 0;

-- 旧库升级: 新增 settled_at 索引
-- CREATE INDEX IF NOT EXISTS idx_settled_at ON settled_matches(settled_at DESC);

-- 旧库升级: players 补"国籍"列
-- ALTER TABLE players ADD COLUMN country TEXT NOT NULL DEFAULT '';

-- 旧库升级: players 补"历史最长连胜"列
-- ALTER TABLE players ADD COLUMN best_streak INTEGER NOT NULL DEFAULT 0;
-- 旧库升级: 已存在的 settled_matches 补列 (SQLite 不支持 IF NOT EXISTS 加列, 重复执行会报错, 可忽略)

-- ALTER TABLE settled_matches ADD COLUMN is_private_room INTEGER NOT NULL DEFAULT 0;

-- 旧库升级: 连胜快照列 (作废回滚据此精确还原 streak / best_streak)
-- 可空且无默认值: NULL 表示"这行产生于加列之前, 没有快照", 回滚走近似分支
-- ALTER TABLE settled_matches ADD COLUMN win_streak_before INTEGER;
-- ALTER TABLE settled_matches ADD COLUMN lose_streak_before INTEGER;
-- ALTER TABLE settled_matches ADD COLUMN win_best_streak_before INTEGER;
-- 注意: is_private_room 目前没有任何写入方 (report.js / settlement.js 都不写该列),
-- 全表恒为 0。私密房不计分是客户端侧靠 rated 魔数隔离实现的, 不依赖此列。
-- 后续若要暴露"私密但计分"的对局才需要补上上报链路, 在此之前查询里带
-- WHERE is_private_room = 0 只是空操作。

-- 旧库升级: presence 表 (实时在线状态) 与 presence_snapshots (趋势快照) 
