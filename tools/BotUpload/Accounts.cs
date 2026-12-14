using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;

namespace BotPlay.Tools
{
    /// <summary>
    /// 存好的 bot 帳號 (BotUploadGui 和 BotWeb 共用): %USERPROFILE%\.autoplay\bl-bot-accounts.json.
    /// 密碼用 Windows DPAPI (目前的 Windows 使用者) 加密, 檔案拿到別台電腦 / 別的使用者都解不開.
    /// 第一次用時把 bl-bot-login.bat (upload.bat 用的那份) 裡的帳號匯入.
    /// </summary>
    public static class Accounts
    {
        sealed class Entry { public string Login; public string Secret; }
        sealed class Store { public string Selected; public List<Entry> Accounts = new List<Entry>(); }

        static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".autoplay");
        static readonly string FilePath = Path.Combine(Dir, "bl-bot-accounts.json");
        static readonly string LegacyBat = Path.Combine(Dir, "bl-bot-login.bat");
        static readonly byte[] Entropy = Encoding.UTF8.GetBytes("BotPlay-bl-bot-accounts");
        static readonly object Lock = new object();

        static Store Load()
        {
            try { if (File.Exists(FilePath)) return JsonConvert.DeserializeObject<Store>(File.ReadAllText(FilePath)) ?? new Store(); }
            catch { }
            var s = new Store();
            // 第一次: 匯入 bl-bot-login.bat 的帳號
            if (ReadLegacy(out string login, out string pw))
            {
                s.Accounts.Add(new Entry { Login = login, Secret = Protect(pw) });
                s.Selected = login;
                Save(s);
            }
            return s;
        }

        static void Save(Store s)
        {
            Directory.CreateDirectory(Dir);
            string tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonConvert.SerializeObject(s, Formatting.Indented));
            File.Move(tmp, FilePath, true);
        }

        static string Protect(string pw) =>
            Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(pw), Entropy, DataProtectionScope.CurrentUser));

        static string Unprotect(string secret)
        {
            try { return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(secret), Entropy, DataProtectionScope.CurrentUser)); }
            catch { return null; }
        }

        /// <summary>bl-bot-login.bat 裡的 set BL_BOT_LOGIN=... / set BL_BOT_PASSWORD=...</summary>
        static bool ReadLegacy(out string login, out string password)
        {
            login = password = null;
            try
            {
                if (!File.Exists(LegacyBat)) return false;
                foreach (var raw in File.ReadAllLines(LegacyBat))
                {
                    var m = Regex.Match(raw.Trim(), "^set\\s+\"?(BL_BOT_LOGIN|BL_BOT_PASSWORD)=(.*?)\"?$", RegexOptions.IgnoreCase);
                    if (!m.Success) continue;
                    if (m.Groups[1].Value.Equals("BL_BOT_LOGIN", StringComparison.OrdinalIgnoreCase)) login = m.Groups[2].Value;
                    else password = m.Groups[2].Value;
                }
            }
            catch { }
            return !string.IsNullOrEmpty(login) && !string.IsNullOrEmpty(password);
        }

        public static List<string> Logins() { lock (Lock) return Load().Accounts.Select(a => a.Login).ToList(); }

        public static string Selected
        {
            get { lock (Lock) { var s = Load(); return s.Accounts.Any(a => a.Login == s.Selected) ? s.Selected : s.Accounts.FirstOrDefault()?.Login; } }
            set { lock (Lock) { var s = Load(); if (s.Accounts.Any(a => a.Login == value)) { s.Selected = value; Save(s); } } }
        }

        public static string Password(string login) { lock (Lock) { var e = Load().Accounts.FirstOrDefault(a => a.Login == login); return e == null ? null : Unprotect(e.Secret); } }

        /// <summary>新增或更新 (同一個 Login 覆蓋密碼), 並設成目前選的</summary>
        public static void Put(string login, string password)
        {
            if (string.IsNullOrWhiteSpace(login) || string.IsNullOrEmpty(password)) return;
            login = login.Trim();
            lock (Lock)
            {
                var s = Load();
                var e = s.Accounts.FirstOrDefault(a => a.Login == login);
                if (e == null) s.Accounts.Add(e = new Entry { Login = login });
                e.Secret = Protect(password);
                s.Selected = login;
                Save(s);
            }
        }

        public static void Remove(string login)
        {
            lock (Lock)
            {
                var s = Load();
                s.Accounts.RemoveAll(a => a.Login == login);
                if (s.Selected == login) s.Selected = s.Accounts.FirstOrDefault()?.Login;
                Save(s);
            }
        }
    }
}
