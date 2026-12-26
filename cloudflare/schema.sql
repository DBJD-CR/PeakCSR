-- 注意: 修改本文件的表/列/索引定义时，请同步更新 src/db/migrate.js 中的建表语句与增量迁移版本
CREATE TABLE IF NOT EXISTS players (steam_id TEXT PRIMARY KEY, player_name TEXT NOT NULL, nickname TEXT NOT NULL DEFAULT '', nickname_updated_at INTEGER NOT NULL DEFAULT 0, elo INTEGER NOT NULL DEFAULT 1000, peak_elo INTEGER NOT NULL DEFAULT 1000, wins INTEGER NOT NULL DEFAULT 0, losses INTEGER NOT NULL DEFAULT 0, draws INTEGER NOT NULL DEFAULT 0, streak INTEGER NOT NULL DEFAULT 0, best_streak INTEGER NOT NULL DEFAULT 0, wins_all_peak INTEGER NOT NULL DEFAULT 0, losses_all_peak INTEGER NOT NULL DEFAULT 0, wins_hardcore INTEGER NOT NULL DEFAULT 0, losses_hardcore INTEGER NOT NULL DEFAULT 0, wins_sprint INTEGER NOT NULL DEFAULT 0, losses_sprint INTEGER NOT NULL DEFAULT 0, games_all_peak INTEGER NOT NULL DEFAULT 0, games_hardcore INTEGER NOT NULL DEFAULT 0, games_sprint INTEGER NOT NULL DEFAULT 0, favorite_map INTEGER NOT NULL DEFAULT -1, disliked_map INTEGER NOT NULL DEFAULT -1, favorite_ascent INTEGER NOT NULL DEFAULT -999, favorite_format INTEGER NOT NULL DEFAULT -1, country TEXT NOT NULL DEFAULT '', updated_at INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS match_reports (invite_code TEXT NOT NULL, reporter_steam_id TEXT NOT NULL, opponent_steam_id TEXT NOT NULL, reporter_name TEXT NOT NULL, opponent_name TEXT NOT NULL, winner_steam_id TEXT NOT NULL, seed INTEGER NOT NULL, level_index INTEGER NOT NULL, ascent INTEGER NOT NULL, format INTEGER NOT NULL, playstyle INTEGER NOT NULL DEFAULT 0, route INTEGER NOT NULL DEFAULT 0, seed_type INTEGER NOT NULL DEFAULT -1, biome_code TEXT NOT NULL DEFAULT '', end_reason TEXT NOT NULL DEFAULT '', segment_weights TEXT NOT NULL DEFAULT '', duration_ms INTEGER NOT NULL, match_start_at INTEGER NOT NULL DEFAULT 0, match_elapsed_ms INTEGER NOT NULL DEFAULT 0, signature TEXT NOT NULL, reporter_progress REAL NOT NULL DEFAULT 0, opponent_progress REAL NOT NULL DEFAULT 0, reporter_entered_nadir INTEGER NOT NULL DEFAULT 0, opponent_entered_nadir INTEGER NOT NULL DEFAULT 0, reporter_splits TEXT NOT NULL DEFAULT '', opponent_splits TEXT NOT NULL DEFAULT '', reporter_curve TEXT NOT NULL DEFAULT '', opponent_curve TEXT NOT NULL DEFAULT '', reporter_events TEXT NOT NULL DEFAULT '', opponent_events TEXT NOT NULL DEFAULT '', reporter_aff_stats TEXT NOT NULL DEFAULT '', opponent_aff_stats TEXT NOT NULL DEFAULT '', is_void INTEGER NOT NULL DEFAULT 0, created_at INTEGER NOT NULL, PRIMARY KEY (invite_code, reporter_steam_id, seed));
CREATE TABLE IF NOT EXISTS settled_matches (match_key TEXT PRIMARY KEY, invite_code TEXT NOT NULL, seed INTEGER NOT NULL, winner_steam_id TEXT NOT NULL, loser_steam_id TEXT NOT NULL, winner_delta INTEGER NOT NULL, loser_delta INTEGER NOT NULL, win_elo_before INTEGER NOT NULL DEFAULT 0, win_elo_after INTEGER NOT NULL DEFAULT 0, lose_elo_before INTEGER NOT NULL DEFAULT 0, lose_elo_after INTEGER NOT NULL DEFAULT 0, win_streak_before INTEGER, lose_streak_before INTEGER, win_best_streak_before INTEGER, level_index INTEGER NOT NULL DEFAULT 0, ascent INTEGER NOT NULL DEFAULT 0, format INTEGER NOT NULL DEFAULT 0, playstyle INTEGER NOT NULL DEFAULT 0, route INTEGER NOT NULL DEFAULT 0, seed_type INTEGER NOT NULL DEFAULT -1, biome_code TEXT NOT NULL DEFAULT '', end_reason TEXT NOT NULL DEFAULT '', segment_weights TEXT NOT NULL DEFAULT '', duration_ms INTEGER NOT NULL DEFAULT 0, winner_progress REAL NOT NULL DEFAULT 0, loser_progress REAL NOT NULL DEFAULT 0, winner_entered_nadir INTEGER NOT NULL DEFAULT 0, loser_entered_nadir INTEGER NOT NULL DEFAULT 0, verify_method TEXT NOT NULL, is_void INTEGER NOT NULL DEFAULT 0, settled_at INTEGER NOT NULL, match_start_at INTEGER NOT NULL DEFAULT 0, is_private_room INTEGER NOT NULL DEFAULT 0);
CREATE TABLE IF NOT EXISTS admin_audit (id INTEGER PRIMARY KEY AUTOINCREMENT, action TEXT NOT NULL, payload TEXT NOT NULL, note TEXT NOT NULL DEFAULT '', created_at INTEGER NOT NULL);
CREATE INDEX IF NOT EXISTS idx_players_elo ON players(elo DESC);
CREATE UNIQUE INDEX IF NOT EXISTS idx_players_nickname ON players(nickname COLLATE NOCASE) WHERE nickname <> '';
CREATE INDEX IF NOT EXISTS idx_settled_winner ON settled_matches(winner_steam_id, settled_at DESC);
CREATE INDEX IF NOT EXISTS idx_settled_loser ON settled_matches(loser_steam_id, settled_at DESC);
CREATE INDEX IF NOT EXISTS idx_settled_invite ON settled_matches(invite_code);
CREATE INDEX IF NOT EXISTS idx_settled_verify ON settled_matches(verify_method, settled_at DESC);

CREATE INDEX IF NOT EXISTS idx_settled_at ON settled_matches(settled_at DESC);
CREATE INDEX IF NOT EXISTS idx_settled_seed ON settled_matches(seed);
CREATE INDEX IF NOT EXISTS idx_reports_key ON match_reports(invite_code, seed, created_at);
CREATE INDEX IF NOT EXISTS idx_reports_reporter ON match_reports(reporter_steam_id, created_at DESC);
CREATE INDEX IF NOT EXISTS idx_reports_opponent ON match_reports(opponent_steam_id, created_at DESC);

CREATE TABLE IF NOT EXISTS player_pbs (steam_id TEXT NOT NULL, category INTEGER NOT NULL, sub_key INTEGER NOT NULL, playstyle INTEGER NOT NULL DEFAULT 0, time_ms INTEGER NOT NULL, level_index INTEGER NOT NULL DEFAULT 0, seed INTEGER NOT NULL DEFAULT 0, ascent INTEGER NOT NULL DEFAULT 0, format INTEGER NOT NULL DEFAULT 0, achieved_at INTEGER NOT NULL, finishes INTEGER NOT NULL DEFAULT 0, total_ms INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (steam_id, category, sub_key, playstyle));
CREATE INDEX IF NOT EXISTS idx_pbs_steam ON player_pbs(steam_id);
CREATE INDEX IF NOT EXISTS idx_pbs_board ON player_pbs(category, sub_key, playstyle, time_ms);

CREATE TABLE IF NOT EXISTS match_splits (match_key TEXT PRIMARY KEY, winner_splits TEXT NOT NULL DEFAULT '[]', loser_splits TEXT NOT NULL DEFAULT '[]', version INTEGER NOT NULL DEFAULT 1, updated_at INTEGER NOT NULL DEFAULT 0);

-- 攀爬曲线: 双方 [[相对开赛毫秒, 进度千分比], ...] 及关键事件 (death/petrify/down) JSON
CREATE TABLE IF NOT EXISTS match_curves (match_key TEXT PRIMARY KEY, winner_curve TEXT NOT NULL DEFAULT '', loser_curve TEXT NOT NULL DEFAULT '', winner_events TEXT NOT NULL DEFAULT '', loser_events TEXT NOT NULL DEFAULT '', winner_aff_stats TEXT NOT NULL DEFAULT '', loser_aff_stats TEXT NOT NULL DEFAULT '', updated_at INTEGER NOT NULL DEFAULT 0);

CREATE TABLE IF NOT EXISTS match_integrity (match_key TEXT NOT NULL, submitter_steam_id TEXT NOT NULL, value_version INTEGER NOT NULL DEFAULT 1, game_elapsed_ms INTEGER NOT NULL DEFAULT 0, real_elapsed_ms INTEGER NOT NULL DEFAULT 0, clock_ratio REAL NOT NULL DEFAULT 1.0, sample_count INTEGER NOT NULL DEFAULT 0, flagged_ticks INTEGER NOT NULL DEFAULT 0, total_ticks INTEGER NOT NULL DEFAULT 0, teleport_ticks INTEGER NOT NULL DEFAULT 0, flight_ticks INTEGER NOT NULL DEFAULT 0, kinematic_ticks INTEGER NOT NULL DEFAULT 0, speed_impossible_ticks INTEGER NOT NULL DEFAULT 0, stamina_no_drain_ticks INTEGER NOT NULL DEFAULT 0, stamina_over_max_ticks INTEGER NOT NULL DEFAULT 0, time_scale_ticks INTEGER NOT NULL DEFAULT 0, clock_mismatch_ticks INTEGER NOT NULL DEFAULT 0, force_win_events INTEGER NOT NULL DEFAULT 0, warp_events INTEGER NOT NULL DEFAULT 0, console_events INTEGER NOT NULL DEFAULT 0, console_samples TEXT NOT NULL DEFAULT '', census_hash TEXT NOT NULL DEFAULT '', census_count INTEGER NOT NULL DEFAULT 0, missing_anchors INTEGER NOT NULL DEFAULT 0, exploit_kinds TEXT NOT NULL DEFAULT '', suspicious INTEGER NOT NULL DEFAULT 0, blocking INTEGER NOT NULL DEFAULT 0, reason TEXT NOT NULL DEFAULT '', created_at INTEGER NOT NULL, PRIMARY KEY (match_key, submitter_steam_id));
CREATE INDEX IF NOT EXISTS idx_integrity_suspicious ON match_integrity(suspicious, created_at DESC);
CREATE INDEX IF NOT EXISTS idx_integrity_submitter ON match_integrity(submitter_steam_id, created_at DESC);
CREATE INDEX IF NOT EXISTS idx_integrity_exploit ON match_integrity(exploit_kinds) WHERE exploit_kinds <> '';

CREATE TABLE IF NOT EXISTS presence (steam_id TEXT PRIMARY KEY, format INTEGER NOT NULL DEFAULT -1, ascent INTEGER NOT NULL DEFAULT -99, playstyle INTEGER NOT NULL DEFAULT 0, phase TEXT NOT NULL DEFAULT 'queued', room_code TEXT NOT NULL DEFAULT '', client_ver TEXT NOT NULL DEFAULT '', first_seen INTEGER NOT NULL, last_seen INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS player_bans (steam_id TEXT PRIMARY KEY, banned INTEGER NOT NULL DEFAULT 0, until_at INTEGER NOT NULL DEFAULT 0, reason TEXT NOT NULL DEFAULT '', created_at INTEGER NOT NULL, updated_at INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS player_behavior (steam_id TEXT PRIMARY KEY, marked INTEGER NOT NULL DEFAULT 0, cooldown_stage INTEGER NOT NULL DEFAULT 0, cooldown_until INTEGER NOT NULL DEFAULT 0, strikes_in_cycle INTEGER NOT NULL DEFAULT 0, warnings INTEGER NOT NULL DEFAULT 0, last_event_at INTEGER NOT NULL DEFAULT 0, updated_at INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS behavior_events (id INTEGER PRIMARY KEY AUTOINCREMENT, reporter_steam_id TEXT NOT NULL, subject_steam_id TEXT NOT NULL, kind TEXT NOT NULL, match_key TEXT NOT NULL DEFAULT '', gap REAL NOT NULL DEFAULT 0, opponent_progress REAL NOT NULL DEFAULT 0, trailing INTEGER NOT NULL DEFAULT 0, malicious INTEGER NOT NULL DEFAULT 0, created_at INTEGER NOT NULL);
CREATE TABLE IF NOT EXISTS player_messages (id TEXT PRIMARY KEY, steam_id TEXT NOT NULL, title TEXT NOT NULL, body TEXT NOT NULL, type TEXT NOT NULL DEFAULT 'SYSTEM', markdown INTEGER NOT NULL DEFAULT 0, created_at INTEGER NOT NULL, expires_at INTEGER NOT NULL DEFAULT 0, created_by TEXT NOT NULL DEFAULT 'admin');
CREATE INDEX IF NOT EXISTS idx_messages_steam ON player_messages(steam_id, created_at DESC);
CREATE INDEX IF NOT EXISTS idx_behavior_subject ON behavior_events(subject_steam_id, created_at DESC);
CREATE INDEX IF NOT EXISTS idx_behavior_trailing ON behavior_events(trailing, created_at DESC);
CREATE INDEX IF NOT EXISTS idx_behavior_malicious ON behavior_events(malicious, created_at DESC);
CREATE INDEX IF NOT EXISTS idx_presence_last_seen ON presence(last_seen DESC);
CREATE INDEX IF NOT EXISTS idx_presence_phase ON presence(phase, last_seen);

CREATE TABLE IF NOT EXISTS presence_snapshots (bucket_at INTEGER PRIMARY KEY, online INTEGER NOT NULL DEFAULT 0, waiting INTEGER NOT NULL DEFAULT 0, active INTEGER NOT NULL DEFAULT 0, detail TEXT NOT NULL DEFAULT '{}');
CREATE INDEX IF NOT EXISTS idx_presence_snapshots_at ON presence_snapshots(bucket_at DESC);

-- 旧库升级: presence 表 (实时在线状态) 与 presence_snapshots (趋势快照)
-- 旧库升级: 为战报按玩家回溯补索引 (加速占位名自愈与 admin player 查档)
-- CREATE INDEX IF NOT EXISTS idx_reports_reporter ON match_reports(reporter_steam_id, created_at DESC);
-- CREATE INDEX IF NOT EXISTS idx_reports_opponent ON match_reports(opponent_steam_id, created_at DESC);

-- 旧库升级: 玩法维度 (纯体术) 列与复合主键
-- 注意: player_pbs 主键变更需要重建表, 直接 ALTER 无法修改 PRIMARY KEY
-- CREATE TABLE player_pbs_new (steam_id TEXT NOT NULL, category INTEGER NOT NULL, sub_key INTEGER NOT NULL, playstyle INTEGER NOT NULL DEFAULT 0, time_ms INTEGER NOT NULL, level_index INTEGER NOT NULL DEFAULT 0, seed INTEGER NOT NULL DEFAULT 0, ascent INTEGER NOT NULL DEFAULT 0, format INTEGER NOT NULL DEFAULT 0, achieved_at INTEGER NOT NULL, finishes INTEGER NOT NULL DEFAULT 0, total_ms INTEGER NOT NULL DEFAULT 0, PRIMARY KEY (steam_id, category, sub_key, playstyle));
-- INSERT INTO player_pbs_new (steam_id, category, sub_key, playstyle, time_ms, level_index, seed, ascent, format, achieved_at, finishes, total_ms) SELECT steam_id, category, sub_key, 0, time_ms, level_index, seed, ascent, format, achieved_at, finishes, total_ms FROM player_pbs;
-- DROP TABLE player_pbs;
-- ALTER TABLE player_pbs_new RENAME TO player_pbs;
-- CREATE INDEX IF NOT EXISTS idx_pbs_steam ON player_pbs(steam_id);
-- CREATE INDEX IF NOT EXISTS idx_pbs_board ON player_pbs(category, sub_key, playstyle, time_ms);
-- ALTER TABLE match_reports ADD COLUMN playstyle INTEGER NOT NULL DEFAULT 0;
-- ALTER TABLE settled_matches ADD COLUMN playstyle INTEGER NOT NULL DEFAULT 0;
-- ALTER TABLE presence ADD COLUMN playstyle INTEGER NOT NULL DEFAULT 0;
-- 旧库升级: 攀爬曲线 (v6)
-- ALTER TABLE match_reports ADD COLUMN reporter_curve TEXT NOT NULL DEFAULT '';
-- ALTER TABLE match_reports ADD COLUMN opponent_curve TEXT NOT NULL DEFAULT '';
-- CREATE TABLE IF NOT EXISTS match_curves (match_key TEXT PRIMARY KEY, winner_curve TEXT NOT NULL DEFAULT '', loser_curve TEXT NOT NULL DEFAULT '', updated_at INTEGER NOT NULL DEFAULT 0);
-- 旧库升级: 本局宝石类型列 (0 黄 / 1 蓝 / 2 红 / 3 绿, -1 未知)
-- ALTER TABLE match_reports ADD COLUMN seed_type INTEGER NOT NULL DEFAULT -1;
-- ALTER TABLE settled_matches ADD COLUMN seed_type INTEGER NOT NULL DEFAULT -1;
-- 旧库升级: 天阶 8 强制天底维度 (双方是否进入过天底, ELO 进度补偿用)
-- ALTER TABLE match_reports ADD COLUMN reporter_entered_nadir INTEGER NOT NULL DEFAULT 0;
-- ALTER TABLE match_reports ADD COLUMN opponent_entered_nadir INTEGER NOT NULL DEFAULT 0;
-- ALTER TABLE settled_matches ADD COLUMN winner_entered_nadir INTEGER NOT NULL DEFAULT 0;
-- ALTER TABLE settled_matches ADD COLUMN loser_entered_nadir INTEGER NOT NULL DEFAULT 0;
