using System;
using System.IO;
using BotPlay.Core;
using Newtonsoft.Json;

namespace BotPlay.Tools
{
    /// <summary>
    /// BotPlay 模型命令列工具 (和遊戲內共用 Core):
    ///   train   &lt;Replays資料夾&gt; &lt;輸出 model.json&gt; [--player ID] [--max 80] [--name 名稱] [--author 作者]
    ///   pack    &lt;model.json&gt; &lt;輸出.apmodel&gt; [--sign 私鑰.xml]
    ///   unpack  &lt;in.apmodel&gt; &lt;輸出 model.json&gt;
    ///   inspect &lt;in.apmodel 或 model.json&gt;
    ///   keygen  &lt;私鑰輸出.xml&gt; &lt;公鑰輸出.xml&gt;
    /// </summary>
    static class Program
    {
        static int Main(string[] args)
        {
            try
            {
                if (args.Length == 0) { Usage(); return 1; }
                switch (args[0])
                {
                    case "train": return Train(args);
                    case "generate": return StandaloneGenerate.Run(args, (x, n, d) => Opt(x, n, d));
                    case "pack": return Pack(args);
                    case "unpack": return Unpack(args);
                    case "inspect": return Inspect(args);
                    case "keygen": return KeyGen(args);
                    default: Usage(); return 1;
                }
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine("错误: " + ex.Message);
                return 2;
            }
        }

        static void Usage()
        {
            Console.WriteLine("ApModelTool train <Replays> <out model.json> [--player ID] [--from yyyy-MM-dd] [--to yyyy-MM-dd] [--days N]\n" +
                              "                  [--per-map 3] [--max 300] [--min-stars 0] [--ranked] [--prefer-acc] [--stars] [--offline] [--game 遊戲路徑] [--name N] [--author A]");
            Console.WriteLine("ApModelTool generate <譜面資料夾或hash> <難度> <模型(.apmodel/model.json/資料夾)> <輸出.bsor> [--left] [--na] [--mode Standard] [--game 遊戲路徑] [--verbose]");
            Console.WriteLine("ApModelTool pack <model.json> <out.apmodel> [--sign private.xml]");
            Console.WriteLine("ApModelTool unpack <in.apmodel> <out model.json>");
            Console.WriteLine("ApModelTool inspect <file>");
            Console.WriteLine("ApModelTool keygen <private.xml> <public.xml>");
        }

        static string Opt(string[] a, string name, string def = null)
        {
            int i = Array.IndexOf(a, name);
            return i >= 0 && i + 1 < a.Length ? a[i + 1] : def;
        }

        static DateTime? Date(string s, bool endOfDay)
        {
            if (string.IsNullOrEmpty(s)) return null;
            var d = DateTime.SpecifyKind(DateTime.ParseExact(s, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);
            return endOfDay ? d.AddDays(1).AddSeconds(-1) : d;
        }

        static int Train(string[] a)
        {
            var sel = new SelectionOptions
            {
                replaysDir = a[1],
                playerId = Opt(a, "--player"),
                fromUtc = Date(Opt(a, "--from"), false),
                toUtc = Date(Opt(a, "--to"), true),
                perMapCap = int.Parse(Opt(a, "--per-map", "3")),
                maxReplays = int.Parse(Opt(a, "--max", "300")),
                minStars = float.Parse(Opt(a, "--min-stars", "0"), System.Globalization.CultureInfo.InvariantCulture),
                rankedOnly = Array.IndexOf(a, "--ranked") >= 0,
                preferAcc = Array.IndexOf(a, "--prefer-acc") >= 0,
            };
            string days = Opt(a, "--days");
            if (days != null) sel.fromUtc = DateTime.UtcNow.Date.AddDays(-int.Parse(days));
            bool useStars = Array.IndexOf(a, "--stars") >= 0 || sel.minStars > 0 || sel.rankedOnly || sel.preferAcc;
            var o = new TrainOptions
            {
                selection = sel,
                modelName = Opt(a, "--name", "my-model"),
                author = Opt(a, "--author", ""),
                gameDir = Opt(a, "--game"),   // 讀譜面 (躲牆 / 炸彈 / 切擊習慣); 不給就從 replay 資料夾往上推
                modVersion = "ApModelTool",
                mode = days != null ? "auto" : "manual",
                rollingDays = days != null ? int.Parse(days) : 0,
                stars = useStars ? new StarService(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(a[2])), "star-cache.json")) : null,
                network = Array.IndexOf(a, "--offline") < 0,
                progress = s => { if (!s.StartsWith("[") && !s.StartsWith("   ")) Console.WriteLine(s); },
            };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var model = ModelTrainer.Train(o, out _);
            File.WriteAllText(a[2], JsonConvert.SerializeObject(model, Formatting.Indented));
            Console.WriteLine($"已写入 {a[2]} ({sw.Elapsed.TotalSeconds:F1}s)");
            foreach (var l in ModelInfoText.Lines(model)) Console.WriteLine("  " + l);
            return 0;
        }

        static int Pack(string[] a)
        {
            string json = File.ReadAllText(a[1]);
            var model = JsonConvert.DeserializeObject<BotPlayModel>(json);
            string err = model.Validate();
            if (err != null) throw new InvalidDataException(err);
            string keyPath = Opt(a, "--sign");
            byte[] bytes = ApModelFile.Pack(json, keyPath != null ? File.ReadAllText(keyPath) : null);
            File.WriteAllBytes(a[2], bytes);
            Console.WriteLine($"已打包 {a[2]} ({bytes.Length} bytes, {(keyPath != null ? "已签名" : "未签名")})");
            return 0;
        }

        static int Unpack(string[] a)
        {
            string json = ApModelFile.Unpack(File.ReadAllBytes(a[1]), out var trust);
            File.WriteAllText(a[2], json);
            Console.WriteLine($"已解包 {a[2]} (签名: {trust})");
            return 0;
        }

        static int Inspect(string[] a)
        {
            string json; ModelTrust trust;
            if (a[1].EndsWith(ApModelFile.Extension, StringComparison.OrdinalIgnoreCase)) json = ApModelFile.Unpack(File.ReadAllBytes(a[1]), out trust);
            else { json = File.ReadAllText(a[1]); trust = ModelTrust.Unpacked; }
            var m = JsonConvert.DeserializeObject<BotPlayModel>(json);
            foreach (var l in ModelInfoText.Lines(m)) Console.WriteLine(l);
            Console.WriteLine($"模板 {m.templates.groups.Count} 组" + (m.templates.fine != null ? $" + 8 方向 {m.templates.fine.Count} 组" : "") + (m.templates.turns != null ? $", 折返轨迹 {System.Linq.Enumerable.Sum(m.templates.turns.groups, g => g.along.Length)} 条" : ""));
            Console.WriteLine($"签名状态: {trust}   指纹: {ApModelFile.Fingerprint(json)}");
            Console.WriteLine($"检查: {m.Validate() ?? "OK"}");
            return 0;
        }

        static int KeyGen(string[] a)
        {
            if (File.Exists(a[1])) throw new IOException("私钥文件已存在, 不覆盖: " + a[1]);
            using (var rsa = System.Security.Cryptography.RSA.Create(2048))
            {
                File.WriteAllText(a[1], rsa.ToXmlString(true));
                File.WriteAllText(a[2], rsa.ToXmlString(false));
            }
            Console.WriteLine($"私钥: {a[1]} (不要外流, 不要进 repo)\n公钥: {a[2]} (贴进 Core/OfficialKey.cs)");
            return 0;
        }
    }
}
