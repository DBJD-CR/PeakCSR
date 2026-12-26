using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using RankedPeak.Services;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using UnityEngine;
using UnityEngine.Networking;

namespace PeakCSR
{
    // 收件箱单条通知
    public sealed class InboxItem
    {
        public string Id = "";
        public bool Local;
        public string Title = "";
        public string Body = "";
        public string Type = "";
        // 本地系统消息的词条键 (随语言切换重新渲染)
        public string TitleKey = "";
        public string BodyKey = "";
        public int Arg;
        public long CreatedAtMs;
        // 正文是否为 Markdown (由远端 content_format 或自动识别决定)
        public bool Markdown;
        // 是否属于全服高推送通告 (仅 UPDATE; TEST 只进收件箱)
        public bool HighPriority;
        // 来自 PCSR 云端 /api/inbox 的定向系统邮件 (非全服公告)
        public bool PlayerMail;
    }

    // 通知中心: 本地系统提示 + PluginCenter 远端通知拉取/缓存/已读/高优四件套触发
    public sealed class NotificationCenter : MonoBehaviour
    {
        // PluginCenter 正确域名
        private const string RemoteBaseUrl = "https://plugincenter.aloys23.link";
        private const string AppSlug = "21f87402-e06f-4d59-ab43-0f4426c9931f";
        private const string AppKey = "tk_nGQC-d4wVc2jgZGJ3hjgVnjV6w2uiU5q";
        private const string FileName = "notifications.json";

        // 插件中心高优通告 60s 轮询; PCSR 定向邮件降频到 300s, 降低 Worker 与 D1 常驻读取
        private const float PollIntervalSeconds = 60f;
        private const float MailPollIntervalSeconds = 300f;
        private float _nextMailFetchTick;
        private const float RetryIntervalSeconds = 25f;
        private const float MinFetchGapSeconds = 15f;
        private const int MaxNotices = 80;
        private const int MaxBroadcastedIds = 200;

        public static NotificationCenter Instance { get; private set; }
        public static event Action OnChanged;

        private sealed class NoticeDto
        {
            [JsonProperty("id")] public string Id = "";
            [JsonProperty("local")] public bool Local;
            [JsonProperty("title")] public string Title = "";
            [JsonProperty("body")] public string Body = "";
            [JsonProperty("type")] public string Type = "";
            [JsonProperty("titleKey")] public string TitleKey = "";
            [JsonProperty("bodyKey")] public string BodyKey = "";
            [JsonProperty("arg")] public int Arg;
            [JsonProperty("at")] public long CreatedAtMs;
            [JsonProperty("markdown")] public bool Markdown;
            [JsonProperty("hp")] public bool HighPriority;
            [JsonProperty("pm")] public bool PlayerMail;
        }

        private sealed class FileDto
        {
            [JsonProperty("version")] public int Version = 2;
            [JsonProperty("notices")] public List<NoticeDto> Notices;
            [JsonProperty("read")] public List<string> Read;
            [JsonProperty("lastSyncMs")] public long LastSyncMs;
            [JsonProperty("broadcasted")] public List<string> Broadcasted;
        }

        private readonly List<InboxItem> _items = new List<InboxItem>();
        private readonly List<InboxItem> _playerMail = new List<InboxItem>();
        private bool _mailFetching;
        private readonly HashSet<string> _read = new HashSet<string>(StringComparer.Ordinal);
        private readonly HashSet<string> _broadcastedIds = new HashSet<string>(StringComparer.Ordinal);
        private readonly List<string> _broadcastedOrder = new List<string>();
        // 本次会话启动后初次拉到的远端通知才允许弹横幅;
        // 但如果未播过的高优通知未读且很新 (30 分钟内), 重启游戏后补播一次, 防止玩家重启刚好错过停服通告
        private bool _loaded;
        private bool _initialFetchDone;
        private bool _fetching;
        private float _nextFetchTick;
        private long _lastFetchAtMs;
        private int _seq;
        private bool _lastBroadcastedDirty;

        private void Awake()
        {
            Instance = this;
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(Instance, this)) Instance = null;
        }

        private void Start()
        {
            Load();
            StartCoroutine(FetchRemoteRoutine());
            StartCoroutine(FetchPlayerMailRoutine());
        }

        private void Update()
        {
            float now = Time.realtimeSinceStartup;
            if (now >= _nextMailFetchTick)
            {
                _nextMailFetchTick = now + MailPollIntervalSeconds;
                if (!_mailFetching) StartCoroutine(FetchPlayerMailRoutine());
            }
            if (now < _nextFetchTick) return;
            _nextFetchTick = now + PollIntervalSeconds;
            if (_fetching) return;
            StartCoroutine(FetchRemoteRoutine());
        }

        private static long NowMs()
        {
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        }

        private static void RaiseChanged()
        {
            Action h = OnChanged;
            if (h != null) h();
        }

        // ===== 读取与统计 =====

        public int UnreadCount
        {
            get
            {
                Load();
                int n = 0;
                for (int i = 0; i < _items.Count; i++)
                {
                    if (_items[i] != null && !_read.Contains(_items[i].Id)) n++;
                }
                for (int i = 0; i < _playerMail.Count; i++)
                {
                    if (_playerMail[i] != null && !_read.Contains(_playerMail[i].Id)) n++;
                }
                return n;
            }
        }

        public bool IsRead(string id)
        {
            if (string.IsNullOrEmpty(id)) return true;
            Load();
            return _read.Contains(id);
        }

        public List<InboxItem> GetItems()
        {
            Load();
            List<InboxItem> copy = new List<InboxItem>(_items);
            copy.AddRange(_playerMail);
            copy.Sort(delegate (InboxItem a, InboxItem b)
            {
                if (a == null) return 1;
                if (b == null) return -1;
                return b.CreatedAtMs.CompareTo(a.CreatedAtMs);
            });
            return copy;
        }

        // ===== 本地消息 =====

        public void PushLocal(string type, string titleKey, string bodyKey, int arg)
        {
            Load();
            long now = NowMs();
            InboxItem item = new InboxItem
            {
                Id = "local:" + now + ":" + (++_seq),
                Local = true,
                Type = type ?? "",
                TitleKey = titleKey ?? "",
                BodyKey = bodyKey ?? "",
                Arg = arg,
                CreatedAtMs = now
            };
            _items.Add(item);
            TrimAndSort();
            Save();
            RaiseChanged();
        }

        public void MarkRead(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            Load();
            if (!_read.Add(id)) return;
            Save();
            RaiseChanged();
        }

        public void MarkAllRead()
        {
            Load();
            bool changed = false;
            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i] != null && _read.Add(_items[i].Id)) changed = true;
            }
            if (!changed) return;
            Save();
            RaiseChanged();
        }

        public void MarkAllReadInclMail()
        {
            MarkAllRead();
            bool changed = false;
            for (int i = 0; i < _playerMail.Count; i++)
            {
                if (_playerMail[i] != null && _read.Add(_playerMail[i].Id)) changed = true;
            }
            if (!changed) return;
            Save();
            RaiseChanged();
        }

        public void RefreshNow(bool force = true)
        {
            if (!_mailFetching) StartCoroutine(FetchPlayerMailRoutine());
            if (_fetching) return;
            if (!force && NowMs() - _lastFetchAtMs < MinFetchGapSeconds * 1000L) return;
            StartCoroutine(FetchRemoteRoutine());
        }

        // 拉取 PCSR 云端定向系统邮件 (与 PluginCenter 公告互不影响)
        private IEnumerator FetchPlayerMailRoutine()
        {
            if (_mailFetching) yield break;
            _mailFetching = true;
            string steamId = "";
            try { steamId = SteamIdentity.GetSteamId64(); } catch { }
            if (string.IsNullOrEmpty(steamId))
            {
                _mailFetching = false;
                yield break;
            }

            CloudLadderClient client = new CloudLadderClient(null);
            List<CloudInboxMessage> list = null;
            yield return client.FetchInboxMessages(steamId, delegate (List<CloudInboxMessage> r) { list = r; });
            _mailFetching = false;
            if (list == null) yield break;

            Load();
            List<InboxItem> nextMail = new List<InboxItem>(list.Count);
            for (int i = 0; i < list.Count; i++)
            {
                CloudInboxMessage m = list[i];
                if (m == null || string.IsNullOrEmpty(m.Id)) continue;
                nextMail.Add(new InboxItem
                {
                    Id = "pm:" + m.Id,
                    Local = false,
                    PlayerMail = true,
                    Title = m.Title ?? "",
                    Body = m.Body ?? "",
                    Type = m.Type ?? "SYSTEM",
                    CreatedAtMs = m.CreatedAtMs > 0 ? m.CreatedAtMs : NowMs(),
                    Markdown = m.Markdown,
                    HighPriority = false
                });
            }

            if (IsSameNoticeList(_playerMail, nextMail)) yield break;

            _playerMail.Clear();
            _playerMail.AddRange(nextMail);
            Save();
            RaiseChanged();
        }

        private static bool IsSameNoticeList(List<InboxItem> a, List<InboxItem> b)
        {
            if (ReferenceEquals(a, b)) return true;
            int na = a != null ? a.Count : 0;
            int nb = b != null ? b.Count : 0;
            if (na != nb) return false;
            for (int i = 0; i < na; i++)
            {
                InboxItem x = a[i];
                InboxItem y = b[i];
                if (x == null || y == null) { if (x != y) return false; continue; }
                if (x.Id != y.Id || x.Title != y.Title || x.Body != y.Body
                    || x.Type != y.Type || x.CreatedAtMs != y.CreatedAtMs || x.Markdown != y.Markdown)
                {
                    return false;
                }
            }
            return true;
        }

        // ===== 远端同步 =====

        private IEnumerator FetchRemoteRoutine()
        {
            if (_fetching) yield break;
            _fetching = true;
            _nextFetchTick = Time.realtimeSinceStartup + PollIntervalSeconds;
            _lastFetchAtMs = NowMs();

            string ver = UnityWebRequest.EscapeURL(Plugin.PluginVersion ?? "0.0.0");
            string url = RemoteBaseUrl + "/api/v1/" + AppSlug + "/notifications/updates?plugin_version=" + ver;

            string text = null;
            bool ok = false;
            long code = 0;
            string err = "";
            using (UnityWebRequest req = UnityWebRequest.Get(url))
            {
                req.timeout = 12;
                req.SetRequestHeader("Accept", "application/json, text/plain, */*");
                req.SetRequestHeader("X-App-Key", AppKey);
                yield return req.SendWebRequest();
                ok = req.result == UnityWebRequest.Result.Success;
                code = req.responseCode;
                err = req.error;
                if (ok && req.downloadHandler != null) text = req.downloadHandler.text;
            }

            _fetching = false;
            if (!ok || string.IsNullOrEmpty(text))
            {
                PcsrLog.LogWarning("[PeakCSR] 拉取云端通知失败 (HTTP " + code + "): " + err + "，" + RetryIntervalSeconds + "s 后重试。");
                _nextFetchTick = Time.realtimeSinceStartup + RetryIntervalSeconds;
                yield break;
            }

            try
            {
                ApplyRemote(text);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 远端通知解析失败: " + ex.Message);
            }
        }

        private void ApplyRemote(string json)
        {
            JToken root = JToken.Parse(json);
            JArray arr = root as JArray;
            if (arr == null) throw new InvalidOperationException("响应不是 JSON 数组");

            List<InboxItem> remote = new List<InboxItem>();
            for (int i = 0; i < arr.Count; i++)
            {
                JToken it = arr[i];
                if (it == null || it.Type != JTokenType.Object) continue;
                if (!BoolOf(it, "is_active")) continue;
                string id = Str(it, "id");
                string title = Str(it, "title");
                string content = Str(it, "content");
                string type = Str(it, "type").Trim().ToUpperInvariant();
                string created = Str(it, "created_at");
                if (string.IsNullOrEmpty(id) || string.IsNullOrEmpty(title) || string.IsNullOrEmpty(type)) continue;
                if (string.IsNullOrEmpty(content)) content = " ";
                if (string.IsNullOrEmpty(created)) created = Str(it, "publish_at");
                long at = ParseIsoMs(created);
                if (at <= 0) at = NowMs();

                string format = Str(it, "content_format").Trim().ToLowerInvariant();
                bool markdown = false;
                if (format == "markdown" || format == "md")
                {
                    markdown = true;
                }
                else if (format.Length == 0)
                {
                    markdown = MarkdownToTmp.LooksLikeMarkdown(content);
                }

                // 高推送权限仅开放给 UPDATE; TEST 与其余类型只进收件箱, 不弹横幅/不播提示音/不推聊天室
                bool highPriority = type == "UPDATE";

                remote.Add(new InboxItem
                {
                    Id = "remote:" + id,
                    Local = false,
                    Title = title,
                    Body = content,
                    Type = type,
                    CreatedAtMs = at,
                    Markdown = markdown,
                    HighPriority = highPriority
                });
            }

            Load();
            List<InboxItem> currentRemote = new List<InboxItem>();
            for (int i = 0; i < _items.Count; i++)
            {
                if (_items[i] != null && !_items[i].Local) currentRemote.Add(_items[i]);
            }
            bool remoteChanged = !IsSameNoticeList(currentRemote, remote);

            if (remoteChanged)
            {
                _items.RemoveAll(delegate (InboxItem x) { return x == null || !x.Local; });
                _items.AddRange(remote);
                TrimAndSort();
            }

            // 触发高优四件套 (仅对未曾播报过的 ID)
            long now = NowMs();
            int triggered = 0;
            for (int i = 0; i < remote.Count; i++)
            {
                InboxItem it = remote[i];
                if (it == null || !it.HighPriority) continue;
                if (_broadcastedIds.Contains(it.Id)) continue;

                // 非首次拉取 (运行中新出现的通知) 一律立即播;
                // 首次拉取时只播最近 48 小时内发布的, 避免历史陈年老 UPDATE 在玩家刚装新版时翻出来轰炸
                bool fresh = (now - it.CreatedAtMs) < 48L * 3600L * 1000L;
                if (!_initialFetchDone && !fresh)
                {
                    _broadcastedIds.Add(it.Id);
                    _lastBroadcastedDirty = true;
                    continue;
                }

                RememberBroadcasted(it.Id);
                triggered++;
                TriggerHighPriorityBroadcast(it, triggered - 1);
            }

            _initialFetchDone = true;
            // 已播报 ID 有新增或远端列表变化时才落盘/刷新 UI, 40s 轮询不再空写文件和空刷面板
            if (remoteChanged || _lastBroadcastedDirty || triggered > 0)
            {
                _lastBroadcastedDirty = false;
                Save();
                RaiseChanged();
            }
            if (remoteChanged || triggered > 0)
            {
                PcsrLog.LogInfo("[PeakCSR] 云端通知已更新: 生效 " + remote.Count + " 条, 本次触发高优播报 " + triggered + " 条。");
            }
        }

        private void RememberBroadcasted(string id)
        {
            if (string.IsNullOrEmpty(id)) return;
            if (!_broadcastedIds.Add(id)) return;
            _lastBroadcastedDirty = true;
            _broadcastedOrder.Add(id);
            while (_broadcastedOrder.Count > MaxBroadcastedIds)
            {
                string oldest = _broadcastedOrder[0];
                _broadcastedOrder.RemoveAt(0);
                _broadcastedIds.Remove(oldest);
            }
        }

        private static bool IsUpdateType(string type)
        {
            return string.Equals(type, "UPDATE", StringComparison.OrdinalIgnoreCase);
        }

        private static void TriggerHighPriorityBroadcast(InboxItem it, int queueIndex)
        {
            try
            {
                string plain = it.Markdown ? MarkdownToTmp.ToPlainText(it.Body) : (it.Body ?? "");
                plain = plain.Replace("\r", " ").Replace("\n", " ").Trim();
                if (plain.Length > 90) plain = plain.Substring(0, 90) + "…";

                // Markdown 详情保留原文供原生块渲染器解析; 非 Markdown 详情走纯文本弹窗
                string richDetail = it.Markdown ? it.Body : (it.Body ?? "");

                string tag = CsrLoc.T("broadcast.tag.update");
                float hold = 14f;

                // 多条同时首次下发时稍微错开投递 (队列本身也会顺序播, 这里只给首条立即播)
                if (queueIndex > 0)
                {
                    if (Instance != null) Instance.StartCoroutine(Instance.DelayedBroadcast(queueIndex * 1.5f, it.Id, tag, it.Title, plain, richDetail, hold, it.Markdown));
                    else BroadcastNoticeToast.Enqueue(it.Id, tag, it.Title, plain, richDetail, hold, true, it.Markdown);
                }
                else
                {
                    BroadcastNoticeToast.Enqueue(it.Id, tag, it.Title, plain, richDetail, hold, true, it.Markdown);
                }

                // 同时投递到聊天框: 既进全服频道显示, 若当前切在房间频道也能立刻看到通告
                string chatLine = "<color=#FFCC40>【" + EscapeRich(tag) + "】" + EscapeRich(it.Title) + "</color>  <color=#FFE8A3>" + EscapeRich(plain) + "</color>";
                LobbyChatService.PushLocalNoticeToAllChannels(chatLine);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 高优通告播报异常: " + ex.Message);
            }
        }

        private IEnumerator DelayedBroadcast(float delay, string id, string tag, string title, string plain, string rich, float hold, bool markdown)
        {
            yield return new WaitForSecondsRealtime(delay);
            BroadcastNoticeToast.Enqueue(id, tag, title, plain, rich, hold, true, markdown);
        }

        private static string EscapeRich(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            return raw.Replace("<", "<noparse><</noparse>").Replace(">", "<noparse>></noparse>");
        }

        private static string Str(JToken t, string key)
        {
            JToken v = t[key];
            return (v != null && v.Type != JTokenType.Null) ? v.ToString() : "";
        }

        private static bool BoolOf(JToken t, string key)
        {
            JToken v = t[key];
            if (v == null || v.Type == JTokenType.Null) return false;
            if (v.Type == JTokenType.Boolean) return v.Value<bool>();
            if (v.Type == JTokenType.String) return string.Equals(v.ToString(), "true", StringComparison.OrdinalIgnoreCase);
            return false;
        }

        private static long ParseIsoMs(string s)
        {
            DateTimeOffset dto;
            if (DateTimeOffset.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out dto))
            {
                return dto.ToUnixTimeMilliseconds();
            }
            return 0;
        }

        private void TrimAndSort()
        {
            _items.Sort(delegate (InboxItem a, InboxItem b)
            {
                if (a == null) return 1;
                if (b == null) return -1;
                return b.CreatedAtMs.CompareTo(a.CreatedAtMs);
            });
            if (_items.Count > MaxNotices)
            {
                _items.RemoveRange(MaxNotices, _items.Count - MaxNotices);
            }
        }

        // ===== 持久化 =====

        private static string SavePath
        {
            get { return PcsrDataPaths.Resolve(FileName); }
        }

        private void Load()
        {
            if (_loaded) return;
            _loaded = true;
            try
            {
                if (!File.Exists(SavePath)) return;
                FileDto dto = JsonConvert.DeserializeObject<FileDto>(File.ReadAllText(SavePath));
                if (dto == null) return;
                _items.Clear();
                _read.Clear();
                _lastFetchAtMs = dto.LastSyncMs;
                if (dto.Read != null)
                {
                    for (int i = 0; i < dto.Read.Count; i++)
                    {
                        if (!string.IsNullOrEmpty(dto.Read[i])) _read.Add(dto.Read[i]);
                    }
                }
                if (dto.Broadcasted != null)
                {
                    for (int i = 0; i < dto.Broadcasted.Count; i++)
                    {
                        string id = dto.Broadcasted[i];
                        if (string.IsNullOrEmpty(id)) continue;
                        if (_broadcastedIds.Add(id)) _broadcastedOrder.Add(id);
                    }
                }
                if (dto.Notices != null)
                {
                    for (int i = 0; i < dto.Notices.Count; i++)
                    {
                        NoticeDto n = dto.Notices[i];
                        if (n == null || string.IsNullOrEmpty(n.Id)) continue;
                        _items.Add(new InboxItem
                        {
                            Id = n.Id,
                            Local = n.Local,
                            Title = n.Title ?? "",
                            Body = n.Body ?? "",
                            Type = n.Type ?? "",
                            TitleKey = n.TitleKey ?? "",
                            BodyKey = n.BodyKey ?? "",
                            Arg = n.Arg,
                            CreatedAtMs = n.CreatedAtMs,
                            Markdown = n.Markdown,
                            HighPriority = IsUpdateType(n.Type) && n.HighPriority,
                            PlayerMail = n.PlayerMail
                        });
                    }
                    _playerMail.Clear();
                    _playerMail.AddRange(_items.FindAll(delegate (InboxItem x) { return x != null && x.PlayerMail; }));
                    _items.RemoveAll(delegate (InboxItem x) { return x == null || x.PlayerMail; });
                }
                TrimAndSort();
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 读取通知缓存失败 (按空处理): " + ex.Message);
            }
        }

        private void Save()
        {
            try
            {
                FileDto dto = new FileDto
                {
                    Version = 2,
                    Notices = new List<NoticeDto>(),
                    Read = new List<string>(),
                    LastSyncMs = _lastFetchAtMs,
                    Broadcasted = new List<string>(_broadcastedOrder)
                };
                for (int i = 0; i < _items.Count; i++)
                {
                    InboxItem it = _items[i];
                    if (it == null) continue;
                    dto.Notices.Add(new NoticeDto
                    {
                        Id = it.Id,
                        Local = it.Local,
                        Title = it.Title,
                        Body = it.Body,
                        Type = it.Type,
                        TitleKey = it.TitleKey,
                        BodyKey = it.BodyKey,
                        Arg = it.Arg,
                        CreatedAtMs = it.CreatedAtMs,
                        Markdown = it.Markdown,
                        HighPriority = it.HighPriority,
                        PlayerMail = false
                    });
                }
                for (int i = 0; i < _playerMail.Count; i++)
                {
                    InboxItem it = _playerMail[i];
                    if (it == null) continue;
                    dto.Notices.Add(new NoticeDto
                    {
                        Id = it.Id,
                        Local = false,
                        PlayerMail = true,
                        Title = it.Title,
                        Body = it.Body,
                        Type = it.Type,
                        CreatedAtMs = it.CreatedAtMs,
                        Markdown = it.Markdown,
                        HighPriority = false
                    });
                }
                foreach (string id in _read) dto.Read.Add(id);

                string path = PcsrDataPaths.PrepareSave(FileName);
                string tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonConvert.SerializeObject(dto));
                if (File.Exists(path)) File.Replace(tmp, path, null);
                else File.Move(tmp, path);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 保存通知缓存失败 (不影响使用): " + ex.Message);
            }
        }
    }
}
