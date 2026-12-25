using System.Collections.Generic;
using UnityEngine;
using BotPlay.Core;

namespace BotPlay
{
    /// <summary>
    /// 真人揮刀模板: 以"切到方塊的瞬間"為 0 點對齊, 統計真人 replay 裡劍的軌跡 (中位數曲線).
    ///   alpha(τ): 沿揮動方向的角度. τ&lt;0 時為負 (預揮, 劍還在後方), τ&gt;0 時為正 (後揮)
    ///   beta(τ) : 偏離揮動平面的側向角度 -> 來回揮時的 "8 字" / 同向復位時的繞圈
    /// 按 (和上一刀揮動方向的夾角 0/45/90/135/180°, 揮動方向, 和上一刀的間隔) 分組; 間隔落在兩組之間時線性插值.
    /// 夾角分組很重要: tech 譜常見的 90° 轉向 (例如 下->右) 預揮是從側邊繞進來的, 和來回揮(180°)、同向復位(0°) 都不一樣.
    /// 資料來自當前載入的 BotPlay 模型 (ModelManager), 訓練見 Core/ModelTrainer.cs.
    /// </summary>
    public static class SwingTemplates
    {
        public sealed class Template
        {
            public readonly int rel;
            public readonly int dir;
            public readonly float gap0, gap1;
            public readonly int count;
            public readonly float[] alpha, beta, alphaVar, betaVar;
            public float Center => 0.5f * (gap0 + gap1);

            public Template(SwingTemplateData g)
            {
                rel = g.rel; dir = g.dir; gap0 = g.gap0; gap1 = g.gap1; count = g.n;
                alpha = g.alpha; beta = g.beta;
                bool v = g.alphaVar != null && g.betaVar != null && g.alphaVar.Length == alpha.Length && g.betaVar.Length == beta.Length;
                alphaVar = v ? g.alphaVar : null; betaVar = v ? g.betaVar : null;
            }
        }

        public const int DirDown = 0, DirUp = 1, DirSide = 2, DirAny = 3;

        /// <summary>
        /// 模板時間軸的倍率 (> 1 = 揮得快): 模板是所有譜混在一起統計的, 真人慢的 acc 譜揮得比快譜慢 (NJS 12 約 1490°/s, NJS 18 約 1730°/s).
        /// 由 MotionGenerator 按譜面 NJS 和模型的 PaceStyle 設定
        /// </summary>
        public static float Pace = 1f;
        public static float PaceFor(float njs)
        {
            var p = ModelManager.Require()?.style?.pace;
            float refNjs = p != null && p.refNjs > 0f ? p.refNjs : DefaultPaceRefNjs;
            float per = p != null ? p.perNjs : DefaultPacePerNjs;
            return Mathf.Clamp(Mathf.Exp((per - PaceIntrinsic) * (njs - refNjs)), 0.8f, 1.2f);
        }
        // 舊模型沒有 pace 時的預設 (作者本人 49 份回放量的)
        const float DefaultPaceRefNjs = 16f, DefaultPacePerNjs = 0.025f;
        // 不縮放時生成器自己就有的斜率 (快譜間隔短, 模板本來就揮得快一點): 49 張譜量到 +1.1%/NJS, 只補差額
        public static float PaceIntrinsic = 0.011f;
        public static bool PaceByNjs = true;

        /// <summary>模型的收勢是照下一刀分組的 (訓練器 v8). 舊模型照上一刀分組, 轉向時收勢偏大, 要縮小 (見 NoteSwingPlanner.PostScale)</summary>
        public static bool PostByNext => ModelManager.Require().templates.postByNext;

        /// <summary>
        /// 揮刀放慢: 兩刀間隔夠長時, 模板的時間拉長成 1 / SlowSwing 倍 (同樣的揮幅花更多時間, 劍速變慢, 收勢也停得更緩), 間隔短的沒有餘裕, 照原樣.
        /// 作者的決定 (2026-12-25): 切中的瞬間不用那麼快, 那種揮完急停只有打 speed 譜的人做得到. 1 = 照模型學到的速度
        /// </summary>
        public static float SlowSwing = 0.75f;
        const float SlowFrom = 0.20f, SlowFull = 0.40f;   // 間隔 (秒) 在這之間逐漸放慢
        static float TimeScale(float gap) => Pace * Mathf.Lerp(1f, SlowSwing, BotPlayMath.SmoothStep((gap - SlowFrom) / (SlowFull - SlowFrom)));

        /// <summary>時間乘上這個就抵消放慢, 照模型原本的速度揮 (保守切法用)</summary>
        public static float FullSpeed(float gap) => Pace / TimeScale(gap);

        // ================= 來回揮的折返軌跡樣本 (真人每次繞的小圈) =================
        static Dictionary<int, List<TurnGroup>> _turns;   // 方向 (sector) -> 按間隔排好的組

        /// <summary>方向 dirKey、間隔 gap 的折返樣本; 沒有 (舊模型 / 樣本不夠) 回傳 null</summary>
        public static TurnGroup Turn(int dirKey, float gap)
        {
            Candidates(RelBack, dirKey);   // 確保已按當前模型建表
            int s = dirKey >> 2;
            // 這個方向沒有就用隔壁的 (斜的 -> 上 / 下)
            foreach (int q in new[] { s, (s + 1) % 8, (s + 7) % 8 })
            {
                if (!_turns.TryGetValue(q, out var list)) continue;
                TurnGroup best = null; float bd = float.MaxValue;
                foreach (var g in list) { float d = gap < g.gap0 ? g.gap0 - gap : gap > g.gap1 ? gap - g.gap1 : 0f; if (d < bd) { bd = d; best = g; } }
                if (best != null) return best;
            }
            return null;
        }

        /// <summary>兩刀之間的折返: normal = 上一刀揮動平面的側向 (和下一刀的取平均); loop = 固定的弧 (度, 去 +loop 回 -loop); group / pick / scale = 抽到的樣本和倍率, 切中前後 calm (占間隔的比例) 內淡出</summary>
        public struct TurnPick { public bool on; public Vector3 normal; public float loop; public TurnGroup group; public int pick; public float scale, calm; }

        /// <summary>第 pick 筆樣本在 u (0 = 上一刀, 1 = 下一刀) 的偏移 (度): along = 沿上一刀的方向, side = 側向 (右手為準)</summary>
        public static void EvalTurn(TurnGroup g, int pick, float u, out float along, out float side)
        {
            along = Smooth(g.along[pick], u); side = Smooth(g.side[pick], u);
        }

        static float Smooth(float[] v, float u)   // Catmull-Rom: 樣本點之間沒有折角
        {
            float x = Mathf.Clamp01(u) * (v.Length - 1); int i = Mathf.Min((int)x, v.Length - 2); float t = x - i;
            float a = v[Mathf.Max(0, i - 1)], b = v[i], c = v[i + 1], d = v[Mathf.Min(v.Length - 1, i + 2)];
            return b + 0.5f * t * (c - a + t * (2f * a - 5f * b + 4f * c - d + t * (3f * (b - c) + d - a)));
        }

        static Dictionary<int, List<Template>> _byKey, _fine, _lists;   // _fine: rel * 8 + 8 個方向的哪一個
        static BotPlayModel _builtFor;
        static float TauStart, TauStep;
        static int TauCount;

        // dirKey (見 DirKey) 的模板, 按間隔排好: 有 8 個方向的細分組就用細分組, 那個間隔沒有的用 下 / 上 / 橫
        static List<Template> Candidates(int rel, int dirKey)
        {
            var coarse = Coarse(rel, dirKey & 3);
            int lk = rel * 64 + dirKey;
            if (_lists.TryGetValue(lk, out var res)) return res;
            res = coarse;
            if (coarse != null && _fine.TryGetValue(coarse[0].rel * 8 + (dirKey >> 2), out var fine))
                res = coarse.ConvertAll(t => fine.Find(f => f.gap0 == t.gap0) ?? t);
            return _lists[lk] = res;
        }

        static List<Template> Coarse(int rel, int dir)
        {
            var model = ModelManager.Require();
            if (_byKey == null || !ReferenceEquals(_builtFor, model))
            {
                _builtFor = model;
                TauStart = model.templates.tauStart;
                TauStep = model.templates.tauStep;
                TauCount = 0;
                _byKey = new Dictionary<int, List<Template>>(); _fine = new Dictionary<int, List<Template>>(); _lists = new Dictionary<int, List<Template>>();
                foreach (var g in model.templates.groups)
                {
                    var t = new Template(g);
                    TauCount = Mathf.Max(TauCount, g.alpha.Length);
                    int k = Key(t.rel, t.dir);
                    if (!_byKey.TryGetValue(k, out var list)) _byKey[k] = list = new List<Template>();
                    list.Add(t);
                }
                foreach (var list in _byKey.Values) list.Sort((a, b) => a.Center.CompareTo(b.Center));
                if (model.templates.fine != null)
                    foreach (var g in model.templates.fine)
                    {
                        int k = g.rel * 8 + g.dir;
                        if (!_fine.TryGetValue(k, out var list)) _fine[k] = list = new List<Template>();
                        list.Add(new Template(g));
                    }
                _turns = new Dictionary<int, List<TurnGroup>>();
                if (model.templates.turns?.groups != null)
                    foreach (var g in model.templates.turns.groups)
                    {
                        if (g.along == null || g.side == null || g.along.Length == 0 || g.along.Length != g.side.Length || g.along[0].Length < 3) continue;
                        if (!_turns.TryGetValue(g.sector, out var l)) _turns[g.sector] = l = new List<TurnGroup>();
                        l.Add(g);
                    }
            }
            // 優先: 同夾角同方向 -> 同夾角任意方向 -> 相鄰夾角 (先往大的找, 0°/45° 資料少)
            for (int d = 0; d <= 4; d++)
            {
                foreach (int r in d == 0 ? new[] { rel } : new[] { rel + d, rel - d })
                {
                    if (r < 0 || r > 4) continue;
                    if (_byKey.TryGetValue(Key(r, dir), out var l1) && l1.Count > 0) return l1;
                    if (_byKey.TryGetValue(Key(r, DirAny), out var l2) && l2.Count > 0) return l2;
                }
            }
            return null;
        }

        static int Key(int rel, int dir) => rel * 10 + dir;

        public const int RelBack = 4, Rel135 = 3, Rel90 = 2, Rel45 = 1, RelSame = 0;
        /// <summary>兩個揮動方向(2D)的夾角分組: 0=0° 1=45° 2=90° 3=135° 4=180°</summary>
        public static int RelBin(Vector3 a, Vector3 b)
        {
            float ang = Vector3.Angle(a, b);
            return ang < 30f ? 0 : ang < 67.5f ? 1 : ang < 112.5f ? 2 : ang < 157.5f ? 3 : 4;
        }

        public static int DirClass(Vector3 cutDir2D)
        {
            if (cutDir2D.y < -0.5f) return DirDown;
            if (cutDir2D.y > 0.5f) return DirUp;
            return DirSide;
        }

        /// <summary>查模板用的方向代碼: DirClass + 4 x 8 個方向的哪一個 (0=→ 2=↑ 4=← 6=↓, 左手鏡像成右手)</summary>
        public static int DirKey(Vector3 cutDir2D, bool isLeft)
        {
            float az = Mathf.Atan2(cutDir2D.y, isLeft ? -cutDir2D.x : cutDir2D.x) * Mathf.Rad2Deg;
            return DirClass(cutDir2D) + 4 * ((Mathf.RoundToInt(az / 45f) + 8) % 8);
        }

        /// <summary>
        /// τ 時刻的 (alpha, beta), 單位: 度. beta 以右手為準.
        /// za / zb: 這一刀和一般的刀差幾個標準差 (揮幅 / 側向弧度), 0 = 中位數的那條曲線. 切中前後 0.03 秒內沒有差別, 0.11 秒以外才完全加上
        /// </summary>
        public static void Eval(int rel, int dir, float gap, float tau, out float alpha, out float beta, float za = 0f, float zb = 0f)
        {
            tau *= TimeScale(gap);
            var list = Candidates(rel, dir);
            alpha = 0f; beta = 0f;
            if (list == null) return;

            Template a = list[0], b = list[0];
            float w = 0f;
            if (gap >= list[list.Count - 1].Center) a = b = list[list.Count - 1];
            else if (gap > list[0].Center)
            {
                for (int i = 0; i + 1 < list.Count; i++)
                {
                    if (gap <= list[i + 1].Center)
                    {
                        a = list[i]; b = list[i + 1];
                        w = (gap - a.Center) / (b.Center - a.Center);
                        break;
                    }
                }
            }
            float ta = Valid(a, tau), tb = Valid(b, tau);
            alpha = Mathf.Lerp(Sample(a.alpha, ta), Sample(b.alpha, tb), w);
            beta = Mathf.Lerp(Sample(a.beta, ta), Sample(b.beta, tb), w);
            if (a.alphaVar != null && b.alphaVar != null)
            {
                float far = BotPlayMath.SmoothStep((Mathf.Abs(tau) - 0.03f) / 0.08f); za *= far; zb *= far;
                if (za != 0f) alpha += za * Mathf.Lerp(Sample(a.alphaVar, ta), Sample(b.alphaVar, tb), w);
                if (zb != 0f) beta += zb * Mathf.Lerp(Sample(a.betaVar, ta), Sample(b.betaVar, tb), w);
            }
            alpha = Compress(alpha);
        }

        /// <summary>
        /// 模板只在 |τ| &lt; 這一組的最短間隔 內代表"這兩刀之間"的動作; 更早 (預揮) / 更晚 (後揮) 的部分其實是上一刀之前 / 下一刀之後的揮動.
        /// 間隔比模板組長時 (例如 0.86 s 用 0.5–0.75 s 那組), 超出的部分停在有效範圍的邊上,
        /// 不然來回揮 (← 然後 →) 會先把劍甩到錯的那一邊再甩回來, 多畫一整圈 (50 Ways E+ 0:55)
        /// </summary>
        static float Valid(Template t, float tau)
        {
            float lim = 0.95f * Mathf.Max(t.gap0, 0.5f * t.Center);
            return Mathf.Clamp(tau, -lim, lim);
        }

        // 超過 AmplitudeKnee 的揮動幅度按 AmplitudeSlope 壓縮, 只防極端角度 (追蹤跳變); 指向軟限位 (<=125°) 另外防戳到頭.
        // 原本 90° / 0.45 壓太多: 真人收勢會揮到離命中方向 115-122°, 生成只到 92°, 兩刀之間的速度只有真人一半.
        // 離線對比真人 replay: 110° / 0.8 的誤差和完全不壓縮一樣 (23.8° vs 原本 25.3°), 速度中位 213 -> 269°/s (真人 339)
        public static float AmplitudeKnee = 110f;
        public const float AmplitudeSlope = 0.8f;
        static float Compress(float a)
        {
            float m = Mathf.Abs(a);
            if (m <= AmplitudeKnee) return a;
            return Mathf.Sign(a) * (AmplitudeKnee + (m - AmplitudeKnee) * AmplitudeSlope);
        }

        /// <summary>預揮最遠點距離命中的時間 (正數, 秒) —— 用來和反應時間比較, 太早就壓縮</summary>
        public static float PreExtremeLead(int rel, int dir, float gap)
        {
            float best = 0f, bestT = 0.1f;
            Candidates(rel, dir);   // 確保 TauStart/TauStep 已按當前模型設定
            for (int i = 0; i < TauCount; i++)
            {
                float tau = TauStart + i * TauStep;
                if (tau >= 0f) break;
                Eval(rel, dir, gap, tau, out float al, out _);
                if (al < best) { best = al; bestT = -tau; }
            }
            return bestT;
        }

        static float Sample(float[] v, float tau)
        {
            float u = (tau - TauStart) / TauStep;
            if (u <= 0f) return v[0];
            if (u >= v.Length - 1) return v[v.Length - 1];
            int i = (int)u;
            return Mathf.Lerp(v[i], v[i + 1], u - i);
        }
    }
}
