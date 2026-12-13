using System;
using System.Collections.Generic;
using System.Text;
using System.Threading.Tasks;
using BotPlay.Core;

namespace BotPlay.Tools
{
    /// <summary>命令列版. 視窗版在 tools/BotUploadGui, 兩邊共用 Uploader.cs.</summary>
    static class Program
    {
        static int Main(string[] args)
        {
            Console.OutputEncoding = Encoding.UTF8;
            try { return Run(args).GetAwaiter().GetResult(); }
            catch (Exception e) { Console.Error.WriteLine("錯誤: " + e.Message); return 1; }
        }

        static void Usage()
        {
            Console.WriteLine("BotUpload <檔案.bsor 或資料夾>... --login <bot 帳號> [--dry-run] [--api " + Uploader.DefaultApi + "] [--allow-foreign]");
            Console.WriteLine();
            Console.WriteLine("  密碼: 讀環境變數 BL_BOT_PASSWORD, 沒有就在終端機輸入 (不會顯示, 也不會存檔).");
            Console.WriteLine("  --dry-run        只檢查檔案, 不登入也不上傳");
            Console.WriteLine("  --allow-foreign  也上傳沒有 BotPlay 浮水印的回放 (預設拒絕, 避免把真人回放傳到 bot 帳號)");
            Console.WriteLine();
            Console.WriteLine("  BeatLeader 每個 IP 每天只能登入失敗 10 次, 所以工具只登入一次, 密碼錯就直接停止.");
        }

        static async Task<int> Run(string[] args)
        {
            var inputs = new List<string>();
            string login = null, api = Uploader.DefaultApi;
            bool dryRun = false, allowForeign = false;
            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--login": login = args[++i]; break;
                    case "--api": api = args[++i]; break;
                    case "--dry-run": dryRun = true; break;
                    case "--allow-foreign": allowForeign = true; break;
                    case "-h": case "--help": Usage(); return 0;
                    default:
                        if (args[i].StartsWith("--")) { Console.Error.WriteLine("未知參數: " + args[i]); Usage(); return 1; }
                        inputs.Add(args[i]); break;
                }
            }
            if (inputs.Count == 0) { Usage(); return 1; }

            var files = Uploader.CollectFiles(inputs, p => Console.Error.WriteLine("找不到: " + p));
            if (files.Count == 0) { Console.Error.WriteLine("沒有可上傳的 .bsor"); return 1; }

            // 1. 先檢查所有檔案, 有問題的不上傳
            var ok = new List<(string path, BsorReplay info)>();
            foreach (var f in files)
            {
                string why = Uploader.Check(f, allowForeign, out var info);
                string name = System.IO.Path.GetFileName(f);
                if (why != null) { Console.WriteLine($"[略過] {name}: {why}"); continue; }
                Console.WriteLine($"[可上傳] {name}: {Uploader.Describe(info)} 本機分數 {info.score}");
                ok.Add((f, info));
            }
            Console.WriteLine($"共 {files.Count} 份, 可上傳 {ok.Count} 份.");
            if (dryRun || ok.Count == 0) return ok.Count == 0 ? 1 : 0;

            if (string.IsNullOrWhiteSpace(login)) { Console.Error.WriteLine("請用 --login 指定 bot 帳號"); return 1; }
            string password = Environment.GetEnvironmentVariable("BL_BOT_PASSWORD");
            if (string.IsNullOrEmpty(password)) password = ReadPassword($"bot 帳號 {login} 的密碼: ");
            if (string.IsNullOrEmpty(password)) { Console.Error.WriteLine("沒有密碼"); return 1; }

            // 2. 登入一次 → 3. 逐份上傳
            using var session = new Uploader.Session(api);
            string err = await session.LoginAsync(login, password);
            password = null;
            if (err != null)
            {
                Console.Error.WriteLine(err);
                Console.Error.WriteLine("已停止, 不會自動重試 (每天只有 10 次機會).");
                return 1;
            }
            Console.WriteLine("登入成功.");

            int uploaded = 0;
            foreach (var (path, info) in ok)
            {
                var r = await session.UploadAsync(path, info);
                Console.WriteLine($"[{System.IO.Path.GetFileName(path)}] {r.Message}");
                if (r.AuthLost) return 1;
                if (r.Uploaded) uploaded++;
                await Task.Delay(1000);   // 別連發
            }
            Console.WriteLine($"完成: 上傳 {uploaded}/{ok.Count} 份.");
            return uploaded == ok.Count ? 0 : 2;
        }

        static string ReadPassword(string prompt)
        {
            Console.Write(prompt);
            if (Console.IsInputRedirected) { var line = Console.ReadLine(); Console.WriteLine(); return line; }
            var sb = new StringBuilder();
            while (true)
            {
                var k = Console.ReadKey(true);
                if (k.Key == ConsoleKey.Enter) break;
                if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
                if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
            }
            Console.WriteLine();
            return sb.ToString();
        }
    }
}
