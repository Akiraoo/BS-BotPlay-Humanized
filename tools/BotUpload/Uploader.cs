using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.Tasks;
using BotPlay.Core;
using Newtonsoft.Json.Linq;

namespace BotPlay.Tools
{
    /// <summary>
    /// BeatLeader bot 帳號上傳 (命令列和視窗版共用).
    /// 流程和 BeatLeader 模組相同: POST /signinoculus (帳號密碼) 拿 cookie → PUT /v2/replayoculus (回放原始位元組).
    /// 伺服器會把回放歸到登入的帳號, 並用遊戲模擬器重播算分 (不採用回放裡寫的分數).
    /// </summary>
    public static class Uploader
    {
        public const string DefaultApi = "https://api.beatleader.com";
        const string Watermark = "BS-BotPlay-Humanized";   // BotPlayGenerator 寫進 customData 的標記

        public static List<string> CollectFiles(IEnumerable<string> inputs, Action<string> missing = null)
        {
            var files = new List<string>();
            foreach (var p in inputs)
            {
                if (Directory.Exists(p)) files.AddRange(Directory.GetFiles(p, "*.bsor").OrderBy(f => f));
                else if (File.Exists(p)) files.Add(p);
                else missing?.Invoke(p);
            }
            return files;
        }

        /// <summary>回傳 null = 可上傳, 否則是略過原因.</summary>
        public static string Check(string path, bool allowForeign, out BsorReplay info)
        {
            info = null;
            try { info = BsorReader.ReadInfo(path); }
            catch (Exception e) { return "讀不到檔頭 (" + e.Message + ")"; }

            // 先看是不是 BotPlay 生成的 (資料夾裡常混著別人的回放快取)
            if (!allowForeign && !HasWatermark(path)) return "沒有 BotPlay 浮水印 (不是 BotPlay 生成的)";
            var v = (info.modVersion ?? "").Split('.');
            // 和伺服器同一個檢查: 只看第二段 >= 3 (所以 "2.0.0" 也會被擋). 舊版 BotPlay 生成的回放要重新生成.
            if (v.Length < 3 || !int.TryParse(v[1], out int minor) || minor < 3) return "舊版 BotPlay 生成的 (版本號 " + info.modVersion + " 伺服器不收), 請重新生成";
            // 自訂譜的 hash 是 40 位十六進位; OST 沒有, 伺服器也無法模擬
            if (info.hash == null || info.hash.Length < 40 || !info.hash.Substring(0, 40).All(Uri.IsHexDigit)) return "不是自訂譜 (OST 譜 bot 不能上傳)";
            if (info.hash.Length > 40) return "WIP 譜 (BeatLeader 上沒有這張譜)";
            if (info.score <= 0) return "分數為 0";
            return null;
        }

        static bool HasWatermark(string path)
        {
            var data = File.ReadAllBytes(path);
            var mark = Encoding.UTF8.GetBytes(Watermark);
            // 浮水印在檔尾的 customData 區, 從後面找比較快
            for (int i = data.Length - mark.Length; i >= 0; i--)
            {
                int k = 0;
                while (k < mark.Length && data[i + k] == mark[k]) k++;
                if (k == mark.Length) return true;
            }
            return false;
        }

        public static string Describe(BsorReplay info) =>
            $"{info.songName} {info.mode}/{info.difficulty}" + (string.IsNullOrEmpty(info.modifiers) ? "" : $" [{info.modifiers}]");

        public static string Trim(string s) { s = (s ?? "").Replace("\r", " ").Replace("\n", " ").Trim(); return s.Length > 300 ? s.Substring(0, 300) + "…" : s; }

        static JToken Get(JObject o, string key) => o.GetValue(key, StringComparison.OrdinalIgnoreCase);

        public sealed class Result
        {
            public bool Uploaded;     // 伺服器收下並上榜
            public bool AuthLost;     // 登入失效, 後面的不用再傳
            public string Message;    // 給人看的一行結果
        }

        /// <summary>一次登入 (cookie 留在這個物件裡), 之後可以傳很多份.</summary>
        public sealed class Session : IDisposable
        {
            readonly string _api;
            readonly CookieContainer _cookies = new CookieContainer();
            readonly HttpClientHandler _handler;
            readonly HttpClient _http;
            public string Login { get; private set; }
            public bool LoggedIn { get; private set; }
            /// <summary>登入帳號的 BeatLeader 玩家 ID / 名字 (GET /user); 拿不到就是 null</summary>
            public string PlayerId { get; private set; }
            public string PlayerName { get; private set; }

            public Session(string api = DefaultApi)
            {
                _api = api.TrimEnd('/');
                _handler = new HttpClientHandler { CookieContainer = _cookies, UseCookies = true, AllowAutoRedirect = false };
                _http = new HttpClient(_handler) { Timeout = TimeSpan.FromMinutes(3) };
                _http.DefaultRequestHeaders.UserAgent.ParseAdd("BotPlay-BotUpload/1.0");
            }

            /// <summary>回傳 null = 成功, 否則是錯誤訊息. 不會自動重試 (BeatLeader 每個 IP 每天只能失敗 10 次).</summary>
            public async Task<string> LoginAsync(string login, string password)
            {
                var form = new FormUrlEncodedContent(new[]
                {
                    new KeyValuePair<string, string>("action", "login"),
                    new KeyValuePair<string, string>("login", login),
                    new KeyValuePair<string, string>("password", password),
                });
                using var resp = await _http.PostAsync(_api + "/signinoculus", form);
                string body = await resp.Content.ReadAsStringAsync();
                if (_cookies.GetCookies(new Uri(_api)).Count == 0)
                    return $"登入失敗 ({(int)resp.StatusCode}): {Trim(body)}";
                Login = login; LoggedIn = true;
                try
                {
                    using var me = await _http.GetAsync(_api + "/user");
                    var p = JObject.Parse(await me.Content.ReadAsStringAsync())["player"];
                    PlayerId = (string)p?["id"]; PlayerName = (string)p?["name"];
                }
                catch { PlayerId = PlayerName = null; }
                return null;
            }

            public async Task<Result> UploadAsync(string path, BsorReplay info)
            {
                var data = await File.ReadAllBytesAsync(path);
                // BeatLeader 會把我們的回放重新處理 / 編碼再存 (真人的回放是照原樣存), 它的編碼器把字串長度寫成字數
                // (不是 UTF-8 位元組數) -> 中文 / 日文歌名的回放在 ChroViewer 等播放器打不開 ("invalid UTF-8" / "truncated").
                // 上傳的那份: 檔頭的歌名 / 譜師只留 ASCII (伺服器不看這兩欄, 用 hash 找譜), 玩家 ID / 名字換成登入的帳號. 本機檔案不動
                data = PrepareHeader(data, PlayerId, PlayerName ?? PlayerId);
                var content = new ByteArrayContent(data);
                content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                using var resp = await _http.PutAsync(_api + "/v2/replayoculus", content);
                string body = await resp.Content.ReadAsStringAsync();
                if (resp.StatusCode == HttpStatusCode.Unauthorized)
                {
                    LoggedIn = false;
                    return new Result { AuthLost = true, Message = "登入失效: " + Trim(body) };
                }
                return Parse(info, resp, body);
            }

            /// <summary>
            /// 改寫 .bsor 檔頭 (13 個字串): playerID / playerName 換成 id / name (null = 不換), songName / mapper 只留 ASCII
            /// (全部都不是 ASCII 時用 hash 前 8 碼 / "-"). 檔頭後面的位元組不動; 格式不對就原樣回傳
            /// </summary>
            public static byte[] PrepareHeader(byte[] b, string id, string name)
            {
                if (b.Length < 6 || BitConverter.ToInt32(b, 0) != 0x442d3d69 || b[5] != 0) return b;
                var str = new List<string>(); int o = 6;
                for (int k = 0; k < 13; k++)
                {
                    if (o + 4 > b.Length) return b;
                    int n = BitConverter.ToInt32(b, o);
                    if (n < 0 || o + 4 + n > b.Length) return b;
                    str.Add(Encoding.UTF8.GetString(b, o + 4, n)); o += 4 + n;
                }
                if (!string.IsNullOrEmpty(id)) { str[3] = id; str[4] = string.IsNullOrEmpty(name) ? id : name; }
                string hash = str[9] ?? "";
                str[10] = AsciiText(str[10], hash.Length >= 8 ? hash.Substring(0, 8).ToLowerInvariant() : "song");
                str[11] = AsciiText(str[11], "-");
                using var ms = new MemoryStream(b.Length + 64);
                ms.Write(b, 0, 6);
                foreach (var s in str)
                {
                    var x = Encoding.UTF8.GetBytes(s);
                    ms.Write(BitConverter.GetBytes(x.Length), 0, 4); ms.Write(x, 0, x.Length);
                }
                ms.Write(b, o, b.Length - o);
                return ms.ToArray();
            }

            static string AsciiText(string s, string empty)
            {
                var sb = new StringBuilder();
                foreach (var c in s ?? "") if (c >= 32 && c <= 126) sb.Append(c); else if (char.IsWhiteSpace(c)) sb.Append(' ');
                var r = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
                r = System.Text.RegularExpressions.Regex.Replace(r, @"\(\s*\)|\[\s*\]", "").Trim(' ', '-');
                return r.Length > 0 ? r : empty;
            }

            static Result Parse(BsorReplay info, HttpResponseMessage resp, string body)
            {
                JObject j = null;
                try { j = JObject.Parse(body); } catch { }
                if (j == null)
                    return new Result { Message = $"HTTP {(int)resp.StatusCode} {Trim(body)}" };

                string status = Get(j, "status")?.ToString();
                string desc = Get(j, "description")?.ToString();
                var score = Get(j, "score") as JObject;
                // ScoreUploadStatus: 1 = Uploaded (新紀錄, description "PB"), 2 = NonPB, 3 = Attempt, 4 = Error
                bool good = resp.IsSuccessStatusCode && (status == "1" || string.Equals(status, "Uploaded", StringComparison.OrdinalIgnoreCase) || (status == null && score != null));
                var sb = new StringBuilder(good ? "成功" : "未上榜");
                if (!string.IsNullOrEmpty(desc)) sb.Append(": " + desc);
                if (score != null)
                {
                    var srv = Get(score, "modifiedScore") ?? Get(score, "baseScore");
                    double acc = (double?)Get(score, "accuracy") ?? 0;
                    sb.Append($" | 伺服器分數 {srv} (本機 {info.score}");
                    if (srv != null && info.score > 0) sb.Append($", 差 {((long)srv - info.score) * 100.0 / info.score:+0.00;-0.00}%");
                    sb.Append($") 準確率 {acc * 100:0.00}%");
                    var pp = Get(score, "pp"); var rank = Get(score, "rank");
                    if (pp != null && (double)pp > 0) sb.Append($" {(double)pp:0.00}pp");
                    if (rank != null) sb.Append($" 名次 #{rank}");
                    int bad = (int?)Get(score, "badCuts") ?? 0, miss = (int?)Get(score, "missedNotes") ?? 0, bomb = (int?)Get(score, "bombCuts") ?? 0, wall = (int?)Get(score, "wallsHit") ?? 0;
                    if (bad + miss + bomb + wall > 0) sb.Append($" 失誤: 切錯 {bad} / 漏 {miss} / 炸彈 {bomb} / 撞牆 {wall}");
                    var sid = Get(score, "id");
                    if (sid != null) sb.Append($" | https://replay.beatleader.com/?scoreId={sid}");
                }
                return new Result { Uploaded = good, Message = sb.ToString() };
            }

            public void Dispose() { _http.Dispose(); _handler.Dispose(); }
        }
    }
}
