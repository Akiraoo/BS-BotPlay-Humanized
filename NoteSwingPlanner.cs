using System;
using System.Collections.Generic;
using UnityEngine;
using BotPlay.Core;

namespace BotPlay
{
    public struct PoseKey
    {
        public float t;
        public Quaternion q;
        public byte tag; // 0=普通, 1=命中幀(躲炸彈時絕不能動), 2=一筆畫結束幀
        public PoseKey(float t, Quaternion q) { this.t = t; this.q = q; this.tag = 0; }
    }

    public struct NoteSwingData
    {
        public float time;
        public float tStart;
        public float tEnd;
        public Quaternion startPose;
        public Quaternion hitPose;
        public Quaternion endPose;
        public bool isChainedWithPrev;
        public Vector3 target;         // 命中時劍要穿過的點 (方塊中心 + 個人的切點偏移; z = 切的時候方塊的深度)
        public NoteData note;          // 對應的方塊 (CutScorer 用)
        public Vector3 noteCenter;     // 切的時候方塊中心的位置 (time 時刻)
        public int cutDirection;       // 譜面上的切割方向 (0..7 箭頭, 8 點塊), 用於反手扭轉
        public Vector3 swingDir;       // 命中時劍的揮動方向 (3D, 垂直於命中指向; 點塊是規劃出來的方向), 手臂模板用

        // 關鍵幀: 時間落在 (上一個音符命中時刻, 本音符命中時刻] 內, 最後一個就是命中幀(時間≈note.time)
        public PoseKey[] keys;
        // 只有最後一個音符才有: 命中之後的後揮/停靠關鍵幀
        public PoseKey[] tail;
    }

    public static class NoteSwingPlanner
    {
        // ================= 可調引數 =================
        public const float PreAngle = 105f;          // 預揮角度(度): 115分要求 >=100, 留 +5 餘量
        public const float PostAngle = 65f;          // 後揮角度(度): 115分要求 >=60, 留 +5 餘量
        public const float MaxAvgSpeed = 2400f;      // 單段揮動平均角速度上限(度/秒), 間隔太短時用它壓縮角度
        public const float NominalPreTime = 0.09f;   // 間隔充足時的預揮時長
        public const float NominalPostTime = 0.07f;  // 間隔充足時的後揮時長
        // 方向一致且間隔 <= 此值 -> 一刀連打(滑塊/疊塊). 本人 260 份回放, 位置沿著揮的方向、方向一致的兩刀: 間隔 50 ms 以內 0~1% 中間有拉回 (一刀帶過),
        // 110 ms 以上 92~100% 有拉回 (分開兩刀). 原本 0.16: 0.12~0.15 s 的兩刀被當成一刀慢慢拖過去, 後一刀幾乎沒有前揮
        public static float ChainGap = 0.09f;
        public const float DotChainGap = 0.02f;      // 點塊(無箭頭): 間隔 <= 此值才沿用上一刀方向(疊塊), 否則上下交替
        public const float ForceChainGap = 0.02f;    // 間隔小於此值 -> 不管方向, 強制一刀打完
        public const float ChainAlign = 0.8f;        // 兩塊切割方向點積 >= 此值才算"同向"
        public const float SliderAlign = 0.65f;      // 滑塊: 兩塊連線方向 和 上一刀切割方向 點積 >= 此值(約49度內, 直箭頭接斜對角滑塊=45度也算)
        public const float SliderDirAlign = 0.5f;    // 滑塊自帶箭頭時: 它的方向和上一刀方向點積 >= 此值(60度內, 不能是反向)
        public const float AlternateDot = -0.3f;     // 點積 <= 此值 -> 反向交替揮(上下上下), 回程即下一刀預揮
        public const float MaxConnectTime = 0.2f;    // 兩刀之間"復位"動作最長時長
        public const float AlternateMaxGap = 0.36f;  // 反向交替只用於間隔 <= 此值(來不及復位)的連續快刀; 間隔更長時 上一刀只做正常後揮(PostAngle),
                                                     // 手停在這個位置(劍朝上), 到下一刀前 MaxConnectTime 才轉到預揮位 -> 不會一揮完就把劍翻到腦後並停在那裡
        public const float LeadInTime = 0.3f;        // 第一刀之前從初始姿態過渡的時間
        const int ArcSteps = 10;                     // 每段弧線的關鍵幀數
        public const float TrackStep = 1f / 120f;    // 模板軌道的關鍵幀間隔
        public const float IdleGap = 2.0f;           // 第一刀之前/最後一刀之後 當作"間隔很長"
        public const float MinPreLead = 0.10f;       // 預揮最遠點至少提前這麼久
        public const float PerceptionDelay = 0.20f;  // 方塊出現後到開始反應的時間
        public static float ReactionTime = 0.60f;
        // 點塊方向規劃: 和上一刀同向(要復位)的代價 = ResetScale * exp(-間隔/ResetTau) + ResetBase
        // 真人資料: 不管間隔多長, 點塊 93% 和上一刀反向; 但一整串點塊的起始方向由後面的箭頭決定, 需要時在長間隔處復位
        public const float ResetScale = 3.0f;
        public const float ResetTau = 0.45f;
        public const float ResetBase = 0.4f;
        public const float StackGap = 0.06f;         // 間隔 <= 此值的兩塊, 真人當成同一刀 (統計模板時也是這樣合併的)
        // 長間隔: 超過這麼久, 後揮完就停在原地, 到預揮視窗才開始下一刀 (不再按來回揮的模板硬插值)
        public const float RestGap = 1.2f;
        public static float BlendDelay = 0f;     // 收勢 -> 下一刀預揮 的交接從間隔的這個比例才開始 (試過 0.15/0.3: 收勢多 2~4° 但誤差變大, 所以維持 0)
        public const float RestFade = 0.35f;    // 方塊從出現到被切的時間(RT), 由 BotPlayGenerator 按 NJS/JD 設定

        // ================= 規劃 =================
        // noArrows = true (NA 無箭頭模式): 所有方塊一律當點塊處理, 完全不看譜面裡的切割方向(tech 之類的方向設計都不管),
        /// <summary>
        /// 同一時間的方塊 (疊塊 / 滑塊) 排成固定順序: 點塊在前 (後面的方向塊會決定它們的方向), 方向塊按揮刀方向先後
        /// (例如往下揮: 上面的先切). 遊戲給的同時間方塊順序不固定, 不排的話"一刀的第一塊/最後一塊"會變, 方向差約 30°.
        /// </summary>
        static List<NoteData> SortStacks(List<NoteData> notes)
        {
            var res = new List<NoteData>(notes.Count);
            for (int i = 0; i < notes.Count;)
            {
                int e = i;
                while (e + 1 < notes.Count && Mathf.Abs(notes[e + 1].time - notes[i].time) < 1e-4f) e++;
                if (e == i) { res.Add(notes[i]); i++; continue; }
                var group = new List<NoteData>();
                for (int k = i; k <= e; k++) group.Add(notes[k]);
                Vector3 d = Vector3.zero;
                foreach (var g in group) if (HasDirection(g)) { d = CutDir(g); break; }
                float Key(NoteData x) { var p = BotPlayMath.GetNotePos(x); return Vector3.Dot(p, d); }
                group.Sort((a, b) =>
                {
                    // 沿揮刀方向先後 (點塊也一樣): 原本點塊一律排在前面, 箭頭在上、點塊在下的往下切會先切下面的點塊再回頭切上面的箭頭,
                    // 刀路在命中時勾一下, 前揮只剩 10% (Replay E+ 0:32, 144 Hz 才量得到)
                    int c = d != Vector3.zero ? Mathf.RoundToInt(Key(a) * 100f).CompareTo(Mathf.RoundToInt(Key(b) * 100f)) : 0;
                    if (c != 0) return c;
                    c = HasDirection(a).CompareTo(HasDirection(b));                   // 點塊在前
                    if (c != 0) return c;
                    c = Key(a).CompareTo(Key(b));
                    if (c != 0) return c;
                    c = BotPlayMath.NoteGrid(b).y.CompareTo(BotPlayMath.NoteGrid(a).y);   // 其餘: 上面的先, 左邊的先
                    return c != 0 ? c : BotPlayMath.NoteGrid(a).x.CompareTo(BotPlayMath.NoteGrid(b).x);
                });
                res.AddRange(group);
                i = e + 1;
            }
            return res;
        }

        /// <summary>
        /// 揮刀規劃的第一步: 每個方塊的切割方向 (點塊由全域性規劃決定) 和是否和上一塊併成同一刀.
        /// 回傳排序後的方塊; dir / chained 和它一一對應. 譜面檢查工具 (BS-HumanizedMapFix) 也用這個判斷復位
        /// </summary>
        public static List<NoteData> PlanDirections(List<NoteData> notes, List<NoteData> bombs, Vector3 wristPos, bool isLeft, bool noArrows,
                                                    out Vector3[] dir, out bool[] chained)
        {
            notes = SortStacks(notes);
            int n = notes.Count;
            dir = new Vector3[n];        // 每一刀的切割方向(2D)
            chained = new bool[n];
            if (n == 0) return notes;

            // 點塊(無箭頭)的方向不再只看上一刀, 而是對整串音符做全域性規劃 (見 PlanDotDirections)
            Vector3[] dotDir = noArrows ? null : PlanDotDirections(notes, isLeft, bombs, wristPos);
            if (dotDir != null)
            {
                // 同時的點塊組: 沿選好的揮刀方向排先後 (SortStacks 排的時候還不知道方向)
                for (int i = 0; i < n;)
                {
                    int e = i;
                    while (e + 1 < n && Mathf.Abs(notes[e + 1].time - notes[i].time) < 1e-4f) e++;
                    if (e > i && DotStackLine(notes, i, out _))
                    {
                        Vector3 d = dotDir[i];
                        var idx = new List<int>(); for (int k = i; k <= e; k++) idx.Add(k);
                        idx.Sort((a, b) => Vector3.Dot(BotPlayMath.GetNotePos(notes[a]), d).CompareTo(Vector3.Dot(BotPlayMath.GetNotePos(notes[b]), d)));
                        var ns2 = new List<NoteData>(); var ds2 = new List<Vector3>();
                        foreach (int k in idx) { ns2.Add(notes[k]); ds2.Add(dotDir[k]); }
                        for (int k = 0; k < ns2.Count; k++) { notes[i + k] = ns2[k]; dotDir[i + k] = ds2[k]; }
                    }
                    i = e + 1;
                }
            }
            for (int i = 0; i < n; i++)
            {
                var note = notes[i];
                float gap = (i > 0) ? note.time - notes[i - 1].time : float.MaxValue;

                if (noArrows) continue; // NA 模式在迴圈結束後統一規劃方向

                Vector3 d;
                bool sliderTail = false;   // 這個塊是不是接在上一個塊後面的滑塊(沿上一刀方向繼續走)
                if (HasDirection(note)) d = CutDir(note);
                else
                {
                    d = dotDir[i];
                    // 點塊滑塊(含斜對角): 規劃結果沿用了上一刀方向 -> 並進同一刀
                    sliderTail = i > 0 && Vector3.Dot(d, dir[i - 1]) >= ChainAlign && IsSliderTail(notes[i - 1], note, dir[i - 1], gap);
                }

                // 同一層(時間幾乎相同)的點塊排在方向塊前面: 它們會被強制併成一刀, 點塊直接用後面方向塊的方向,
                // 否則點塊會先按"和上一刀反向"隨便猜一個方向, 導致整刀的預揮平面/交替判定都錯
                if (!HasDirection(note) && i + 1 < n && notes[i + 1].time - note.time <= ForceChainGap && HasDirection(notes[i + 1]))
                    d = CutDir(notes[i + 1]);
                dir[i] = d;

                chained[i] = i > 0 &&
                             (gap <= ForceChainGap ||
                              sliderTail ||
                              (gap <= ChainGap && (Vector3.Dot(dir[i - 1], d) >= ChainAlign ||
                                                   IsSliderTail(notes[i - 1], note, dir[i - 1], gap, d))));
            }

            if (noArrows)
            {
                PlanNoArrowStrokes(notes, dir, chained);
                // 同時的方塊照揮的方向排先後 (SortStacks 排的時候還不知道方向), 不然劍要倒著切回去
                for (int i = 0; i < n;)
                {
                    int e = i;
                    while (e + 1 < n && Mathf.Abs(notes[e + 1].time - notes[i].time) < 1e-4f) e++;
                    Vector3 d = dir[i];
                    if (e > i) notes.Sort(i, e - i + 1, Comparer<NoteData>.Create((a, b) => Vector3.Dot(BotPlayMath.GetNotePos(a), d).CompareTo(Vector3.Dot(BotPlayMath.GetNotePos(b), d))));
                    i = e + 1;
                }
            }
            return notes;
        }

        // 第一刀從上往下, 之後上下交替; 能一刀砍的(按普通模式的 ForceChainGap/DotChainGap/ChainGap/ChainAlign 判定)合成一刀
        /// <summary>
        /// 預揮路徑穿過頭時, 把那一刀的揮動方向往旁邊歪一點 (遊戲裡箭頭方向 ±60° 內都算切對), 預揮就從頭的側邊經過.
        /// 不然躲頭只能事後把劍硬推開, 推的方向和揮動方向不合時劍會繞頭半圈再一下甩回來 (awful E+ 0:29 右手 ← 接 ↓, 一幀 3000°/s).
        /// 做法: 先照原樣規劃, 找出預揮劍身進到頭心 HeadTiltPen 以內的筆畫, 往兩邊各試 HeadTiltAngles, 每一筆挑穿頭最少的, 再規劃一次.
        /// </summary>
        public static float[] HeadTiltAngles = { 20f, 30f, 40f };
        public static float HeadTiltPen = 0.04f;
        public static float HeadTiltClean = 0.04f;    // 歪完要穿頭不超過這個才採用 (剩下的交給 MotionGenerator 躲頭輕輕推開)
        public static float HeadTiltPenCost = 1500f;  // 選歪法時, 穿頭 1 cm 算多轉 15°   // 劍身離頭心比 MotionGenerator.HeadClear 還近這麼多 (米) 才歪
        public static bool HeadTilt = true;        // debug: false = 不歪 (舊版)
        // 箭頭轉向 + 躲頭加起來最多歪幾度: 遊戲容許 ±60°, 留 20° 給手臂動作 / 抖動
        // (Myths E+ 27.40 s: 轉向 30° + 躲頭 40° = 70°, 伺服器判切錯)
        public static float MaxTotalTilt = 40f;
        /// <summary>
        /// 照遊戲判定會切錯 / 漏的方塊 (MotionGenerator 生成完模擬出來的): 重新規劃時這幾刀用保守的切法 ——
        /// 在方塊時間切 (不提早)、不照箭頭轉向歪、不躲頭歪、不放慢、不加每刀的變化
        /// </summary>
        public static readonly HashSet<NoteData> SafeNotes = new HashSet<NoteData>(new BotPlayMath.RefEq());
        /// <summary>
        /// 保守切法還是切錯 / 漏的: 上一刀收完就提早把劍帶到這一刀的預備位置 (間隔的前半段就到), 前面的炸彈也不用最小偏移躲, 而且揮小一點 (HardSwing).
        /// 不然劍會被炸彈擋在另一側甚至繞到背後 (那裡關節轉不過去, 會被拖慢), 炸彈過完才甩過來, 來不及. 少拿幾分也要切到
        /// </summary>
        public static readonly HashSet<NoteData> SafeNotesHard = new HashSet<NoteData>(new BotPlayMath.RefEq());

        /// <summary>
        /// 箭頭轉向: 和上一刀比要轉向時, 實際揮的方向往"少轉"那邊歪 (遊戲 ±60° 內都算切對). 真人轉 90° 間隔 0.2 s 時中位歪 16°, 前 10% 歪 40° 以上;
        /// 照箭頭正方向揮的話, 預揮要先舉到正對面, tech 譜會繞一大圈 (Zombies E+ 左手 ↑ 接 ←: 真人兩刀間劍轉 130°, 生成器 296°).
        /// 歪多少照模型的 style.arrows 抽樣 (同一個分位在同一張譜固定), 舊模型沒有就照箭頭揮.
        /// </summary>
        public static bool ArrowFlow = true;
        public static float ArrowFlowScale = 1f;
        public static float HardSwing = 0.6f;      // SafeNotesHard 的預揮和前一刀的收勢縮成幾倍
        // 每一刀提早多少切、轉向時歪多少, 在模型學到的分佈裡只取中間這麼多 (1 = 照真人的分散程度, 0 = 每一刀都一樣).
        // 作者的決定 (2026-12-25): 切的路徑要穩定, 反應慢了 / 切歪了的那些不用學
        public static float CutSpread = 0.3f;
        public static float BackLeanScale = 1f;     // 來回揮的習慣傾斜 (style.arrows.back) 照幾倍做
        public static float ArrowFlowMax = 30f;     // 最多歪這麼多 (平滑 / 手臂動作還會再多偏 10~20°, 試過 40: 實際偏到 51°, 太接近 60° 的判定)

        static float[] PlanArrowFlow(List<NoteData> notes, List<NoteData> bombs, Vector3 wristPos, bool isLeft)
        {
            var af = ArrowFlow ? ModelManager.Current?.style?.arrows : null;
            if (af == null) return null;
            var sorted = PlanDirections(notes, bombs, wristPos, isLeft, false, out var dir, out var chained);
            int n = sorted.Count;
            var tilt = new float[n];
            var rng = new System.Random(unchecked(n * 31 + (isLeft ? 7 : 13)));
            bool any = false;
            for (int i = 1; i < n; i++)
            {
                float u = 0.5f + ((float)rng.NextDouble() - 0.5f) * CutSpread;
                if (chained[i] || !HasDirection(sorted[i]) || SafeNotes.Contains(sorted[i])) continue;
                // 一刀切好幾顆 (疊塊 / 滑塊) 不歪: 方塊沿著箭頭排成一線, 歪了切面就碰不到後面那幾顆 (APT E+ 離中心 20~30 cm)
                if (i + 1 < n && chained[i + 1]) continue;
                float gap = sorted[i].time - sorted[i - 1].time;
                Vector3 a = -dir[i - 1], b = dir[i];
                a.z = 0f; b.z = 0f;
                if (a.sqrMagnitude < 1e-6f || b.sqrMagnitude < 1e-6f) continue;
                float turn = Mathf.Atan2(a.x * b.y - a.y * b.x, a.x * b.x + a.y * b.y) * Mathf.Rad2Deg;   // a -> b 的有號角 (逆時針為正)
                if (Mathf.Abs(turn) < 22.5f)
                {
                    // 來回揮: 一去一回各自往習慣的方向偏一點, 兩條線交叉, 劍繞成弧而不是原路折返
                    float z = Mathf.Clamp((float)Gauss(rng), -1.5f, 1.5f) * LeanVariation * BotPlayMath.SmoothStep((gap - 0.15f) / 0.25f);
                    float lean = af.Back(isLeft, (int)sorted[i].cutDirection, Mathf.RoundToInt(BotPlayMath.NoteGrid(sorted[i]).x), z) * BackLeanScale * BotPlayMath.SmoothStep((gap - 0.05f) / 0.10f);
                    if (lean != 0f) { tilt[i] = Mathf.Clamp(lean, -ArrowFlowMax, ArrowFlowMax); any = true; }
                    continue;
                }
                float dev = af.Sample(Mathf.Abs(turn), gap, u);
                if (float.IsNaN(dev) || Mathf.Abs(turn) < 22.5f) continue;
                // 往多轉那邊歪的不照做 (真人那種多半是下一刀的關係, 生成器照做只會繞更大圈)
                dev = Mathf.Clamp(dev * ArrowFlowScale, 0f, ArrowFlowMax);
                // 正 = 往上一刀反方向 (a) 轉: turn 是 a -> b 的有號角, 所以往回轉 -sign(turn)
                tilt[i] = -Mathf.Sign(turn) * dev;
                any = true;
            }
            return any ? tilt : null;
        }

        public static List<NoteSwingData> PlanSwings(List<NoteData> notes, List<NoteData> bombs, Vector3 wristPos, bool isLeft, bool noArrows = false)
        {
            var flow = noArrows ? null : PlanArrowFlow(notes, bombs, wristPos, isLeft);
            var res = PlanSwingsCore(notes, bombs, wristPos, isLeft, noArrows, flow, out var pen, out _, out var sorted);
            if (!HeadTilt || noArrows || pen == null) return res;
            int n = pen.Length;
            var cand = new List<int>();
            for (int i = 0; i < n; i++) if (pen[i] > HeadTiltPen && HasDirection(sorted[i]) && !SafeNotes.Contains(sorted[i])) cand.Add(i);
            if (cand.Count == 0) return res;

            var best = flow != null ? (float[])flow.Clone() : new float[n];
            var bestPen = (float[])pen.Clone();
            var bestTravel = new float[n];
            for (int i = 0; i < n; i++) bestTravel[i] = float.MaxValue;
            foreach (float ang in HeadTiltAngles)
                foreach (float sgn in new[] { 1f, -1f })
                {
                    var tilt = flow != null ? (float[])flow.Clone() : new float[n];
                    foreach (int i in cand) tilt[i] = Mathf.Clamp((flow != null ? flow[i] : 0f) + sgn * ang, -MaxTotalTilt, MaxTotalTilt);
                    PlanSwingsCore(notes, bombs, wristPos, isLeft, noArrows, tilt, out var p2, out var tr2, out _);
                    // 只採用歪完幾乎不穿頭的 (只穿淺一點的反而會多一次扭); 其中挑 預揮轉的角度 + 穿頭代價 最小的 (從同一側回來, 不從背後繞)
                    foreach (int i in cand)
                    {
                        float cost = tr2[i] + HeadTiltPenCost * p2[i];
                        if (p2[i] <= HeadTiltClean && cost < bestTravel[i]) { bestPen[i] = p2[i]; bestTravel[i] = cost; best[i] = tilt[i]; }
                    }
                }
            bool any = false;
            foreach (int i in cand) if (best[i] != (flow != null ? flow[i] : 0f)) { any = true; Plugin.Log?.Debug($"[HeadTilt] {(isLeft ? "L" : "R")} t={sorted[i].time:F2} 歪 {best[i]:F0}° 穿頭 {pen[i]:F2} -> {bestPen[i]:F2} m"); }
            return any ? PlanSwingsCore(notes, bombs, wristPos, isLeft, noArrows, best, out _, out _, out _) : res;
        }

        static List<NoteSwingData> PlanSwingsCore(List<NoteData> notes, List<NoteData> bombs, Vector3 wristPos, bool isLeft, bool noArrows,
                                                   float[] tilt, out float[] headPen, out float[] preTravel, out List<NoteData> sortedNotes)
        {
            // ---------- 1. 決定每一刀的方向, 以及是否和上一刀合併成一刀 ----------
            notes = PlanDirections(notes, bombs, wristPos, isLeft, noArrows, out var dir, out var chained);
            sortedNotes = notes;
            headPen = null; preTravel = null;
            int n = notes.Count;
            var result = new List<NoteSwingData>(n);
            if (n == 0) return result;
            if (tilt != null)
            {
                float cur = 0f;
                for (int i = 0; i < n; i++)
                {
                    if (!chained[i]) cur = tilt[i];   // 同一筆 (連打) 一起歪
                    if (cur != 0f) dir[i] = Quaternion.AngleAxis(cur, Vector3.forward) * dir[i];
                }
            }

            var v = new Vector3[n];          // 手腕 -> 方塊 的視線方向 (手腕位置不變)
            var axis = new Vector3[n];       // 揮動平面法線
            var hitQ = new Quaternion[n];
            for (int i = 0; i < n; i++)
            {
                // 手腕會跟著劍的指向移動, 所以命中姿態要用不動點求解, 保證劍尖仍然正好穿過方塊中心
                hitQ[i] = HumanModel.AimAt(isLeft, BotPlayMath.GetNotePos(notes[i]));
                v[i] = hitQ[i] * Vector3.forward;
            }

            for (int i = 0; i < n; i++)
            {
                Vector3 ax = Vector3.Cross(v[i], dir[i]);
                if (ax.sqrMagnitude < 1e-4f) ax = Vector3.Cross(v[i], Vector3.up);
                axis[i] = ax.normalized;
            }

            // ---------- 2. 分組成"筆畫"(一刀可以打多個塊) ----------
            var strokes = new List<int[]>();
            for (int i = 0; i < n;)
            {
                int e = i;
                while (e + 1 < n && chained[e + 1]) e++;
                strokes.Add(new[] { i, e });
                i = e + 1;
            }
            int m = strokes.Count;

            // ---------- 2.5 個人的切擊習慣: 每一筆提早多少切 (深度), 切面偏離中心多少 ----------
            // 模型沒有 cuts 時: 方塊時間命中, 瞄準 CutDistanceZ 的中心 (和舊版一樣)
            var hitT = new float[n];
            var center = new Vector3[n];
            var aim = new Vector3[n];
            PlanCutHabits(notes, strokes, axis, isLeft, noArrows, hitT, center, aim);
            for (int i = 0; i < n; i++)
            {
                if (aim[i] == center[i] && center[i].z == BotPlayMath.CutDistanceZ) continue;
                hitQ[i] = HumanModel.AimAt(isLeft, aim[i]);
                v[i] = hitQ[i] * Vector3.forward;
                Vector3 ax = Vector3.Cross(v[i], dir[i]);
                if (ax.sqrMagnitude < 1e-4f) ax = Vector3.Cross(v[i], Vector3.up);
                axis[i] = ax.normalized;
            }
            if (DebugKeysTo > DebugKeysFrom) foreach (var st in strokes) if (st[1] - st[0] >= 3 && notes[st[0]].time >= DebugKeysFrom && notes[st[0]].time <= DebugKeysTo) Plugin.Log?.Info($"stroke {(isLeft ? "L" : "R")} {notes[st[0]].time:F3}-{notes[st[1]].time:F3} n={st[1] - st[0] + 1} dur={notes[st[1]].time - notes[st[0]].time:F3}");

            // ---------- 3. 每個筆畫和前後筆畫的關係 (間隔, 是否來回反向) ----------
            // 命中姿態統一用 HumanModel.Compose 的滾轉約定 (只有指向重要, 滾轉之後會換成真人模型)
            for (int i = 0; i < n; i++) hitQ[i] = HumanModel.Compose(v[i], 0f);

            var sStart = new float[m];
            var sEnd = new float[m];
            var gapPrev = new float[m];
            var gapNext = new float[m];
            var relPrev = new int[m];   // 和上一筆揮動方向的夾角分組 (SwingTemplates.RelBin)
            var relNext = new int[m];
            var preScale = new float[m];
            for (int k = 0; k < m; k++)
            {
                sStart[k] = hitT[strokes[k][0]];
                sEnd[k] = hitT[strokes[k][1]];
            }
            for (int k = 0; k < m; k++)
            {
                if (k == 0) { gapPrev[k] = IdleGap; relPrev[k] = SwingTemplates.RelBack; }
                else
                {
                    gapPrev[k] = sStart[k] - sStart[k - 1];
                    relPrev[k] = SwingTemplates.RelBin(dir[strokes[k - 1][1]], dir[strokes[k][0]]);
                }
                if (k == m - 1) { gapNext[k] = IdleGap; relNext[k] = SwingTemplates.RelBack; }
                else
                {
                    gapNext[k] = sStart[k + 1] - sStart[k];
                    relNext[k] = SwingTemplates.RelBin(dir[strokes[k][1]], dir[strokes[k + 1][0]]);
                }

                // 反應時間限制: 方塊出現後還要一點時間才看得到/反應過來, 預揮最遠點不能比這更早.
                // 太早的話把模板的預揮部分在時間上壓縮 (RT 由 NJS / JD 算出, 見 BotPlayGenerator)
                int s0 = strokes[k][0];
                float lead = SwingTemplates.PreExtremeLead(relPrev[k], SwingTemplates.DirKey(dir[s0], isLeft), gapPrev[k]);
                float maxLead = Mathf.Max(MinPreLead, ReactionTime - PerceptionDelay);
                preScale[k] = lead > maxLead ? lead / maxLead : 1f;
            }

            // ---------- 4. 用真人揮刀模板生成統一的關鍵幀軌道 ----------
            //  命中幀之間: 上一筆的後揮模板 和 下一筆的預揮模板 混合 (在下一筆的揮動座標系裡對角度插值,
            //  這樣同向復位時劍會從前方/側邊繞回去, 來回揮時則是一條帶 8 字偏移的往返弧)
            var track = new List<PoseKey>(n * 16);
            var hitIdx = new int[n];
            var endQ = new Quaternion[n];
            var endT = new float[n];
            for (int i = 0; i < n; i++) { endQ[i] = hitQ[i]; endT[i] = hitT[i]; }

            float side = isLeft ? -1f : 1f;   // 模板的側向角以右手為準, 左手映象

            // 某一筆的預揮 / 後揮在 t 時刻的 (alpha, beta), 以及對應的座標系
            Vector3 FrameDir(int i, float alpha, float beta)
            {
                Vector3 fc = v[i];
                Vector3 d3 = dir[i] - Vector3.Dot(dir[i], fc) * fc;
                if (d3.sqrMagnitude < 1e-6f) d3 = Vector3.Cross(axis[i], fc);
                d3.Normalize();
                Vector3 nn = Vector3.Cross(fc, d3);
                float a = alpha * Mathf.Deg2Rad, b = beta * side * Mathf.Deg2Rad;
                return (Mathf.Cos(b) * (Mathf.Cos(a) * fc + Mathf.Sin(a) * d3) + Mathf.Sin(b) * nn).normalized;
            }
            // 長串 (Noodle 長條 / 長鏈條, 見 HandMotionContext.StripMinNotes): 真人是慢慢切進去、沿路拖、再慢慢收,
            // 進出的劍速只有 6~10 m/s; 套一般的預揮 / 收勢模板會在頭尾猛甩一下 (30~40 m/s). 頭尾的幅度縮小
            // (一般的鏈條也是好幾個方塊一刀, 但那是 1 個鏈條頭 + 切片, 真人照樣大力揮: 只數普通方塊)
            float Amp(int k) => IsStrip(notes, strokes[k][0], strokes[k][1]) ? StripSwingAmp : 1f;
            // 舊模型的收勢要縮小 (PostScale), 但下排往上揮不動: 那一刀自己的收勢, 和接到它之前那一刀的收勢 (往下壓到底才有足夠的預揮)
            bool LowUp(int i) => BotPlayMath.NoteGrid(notes[i]).y < 0.5f && dir[i].y > 0.5f;
            var shrinkPost = new bool[m];
            for (int k = 0; k < m; k++)
                shrinkPost[k] = !SwingTemplates.PostByNext && !LowUp(strokes[k][1]) && !(k + 1 < m && LowUp(strokes[k + 1][0]));
            // 每一刀的揮幅 / 弧度都和一般的刀差一點 (差多少是模型學到的), 不然每次來回都走一模一樣的路. 同一張譜每次生成都一樣
            float[] zPreA = new float[m], zPreB = new float[m], zPostA = new float[m], zPostB = new float[m];
            bool[] safeStroke = new bool[m], hardStroke = new bool[m];
            for (int k = 0; k < m; k++)
                for (int i = strokes[k][0]; i <= strokes[k][1]; i++) { safeStroke[k] |= SafeNotes.Contains(notes[i]); hardStroke[k] |= SafeNotesHard.Contains(notes[i]); }
            if (SwingVariation > 0f)
                for (int k = 0; k < m; k++)
                {
                    if (safeStroke[k] || strokes[k][1] > strokes[k][0]) continue;   // 一刀切好幾顆的要走得準, 不加變化
                    var rng = new System.Random(unchecked(Mathf.RoundToInt(notes[strokes[k][0]].time * 1000f) * 397 ^ (isLeft ? 9173 : 40503)));
                    // 間隔短的來回沒有餘裕: 弧再彎一點, 切中前就還在橫移, 前揮不算數
                    float Z(float gap) => Mathf.Clamp((float)Gauss(rng), -1.5f, 1.5f) * SwingVariation * BotPlayMath.SmoothStep((gap - 0.15f) / 0.25f);
                    zPreA[k] = Z(gapPrev[k]); zPreB[k] = Z(gapPrev[k]); zPostA[k] = Z(gapNext[k]); zPostB[k] = Z(gapNext[k]);
                }
            void PreAB(int k, float t, out float a, out float b)
            {
                int i = strokes[k][0];
                SwingTemplates.Eval(relPrev[k], SwingTemplates.DirKey(dir[i], isLeft), gapPrev[k], (t - sStart[k]) * preScale[k] * (safeStroke[k] ? SwingTemplates.FullSpeed(gapPrev[k]) : 1f), out a, out b, zPreA[k], zPreB[k]);
                float g = Amp(k) * (hardStroke[k] ? HardSwing : 1f); a *= g; b *= g;
            }
            void PostAB(int k, float t, out float a, out float b)
            {
                int i = strokes[k][1];
                SwingTemplates.Eval(relNext[k], SwingTemplates.DirKey(dir[i], isLeft), gapNext[k], t - sEnd[k], out a, out b, zPostA[k], zPostB[k]);
                if (shrinkPost[k] && a > 0f) a = SoftShrink(a);
                float g = Amp(k) * (k + 1 < m && hardStroke[k + 1] ? HardSwing : 1f); a *= g; b *= g;
            }
            // 預揮視窗: 從最遠點再往前留一點準備時間
            float PreWindow(int k) => Mathf.Min(0.75f, SwingTemplates.PreExtremeLead(relPrev[k], SwingTemplates.DirKey(dir[strokes[k][0]], isLeft), gapPrev[k]) / preScale[k] + 0.15f);
            var turn = new SwingTemplates.TurnPick[m];   // 來回揮的折返要加多少弧 (PlanTurns)
            Vector3 WithTurn(int k, float u, Vector3 f)
            {
                var q = turn[k];
                if (!q.on) return f;
                float al = 0f, si = 0f;
                if (q.group != null)
                {
                    SwingTemplates.EvalTurn(q.group, q.pick, u, out al, out si);
                    float calm = q.scale * BotPlayMath.SmoothStep(Mathf.Min(u, 1f - u) / q.calm); al *= calm; si *= calm * side;
                }
                si += q.loop * Mathf.Sin(2f * Mathf.PI * u);
                Vector3 e = Vector3.Cross(q.normal, f);
                if (e.sqrMagnitude < 0.04f) return f;   // 劍幾乎和側向平行: 方向不可靠
                e.Normalize();
                Vector3 s = Vector3.Cross(f, e);
                return (f + e * Mathf.Tan(al * Mathf.Deg2Rad) + s * Mathf.Tan(si * Mathf.Deg2Rad)).normalized;
            }
            Vector3 PreDir(int k, float t) { PreAB(k, t, out float a, out float b); return FrameDir(strokes[k][0], a, b); }
            Vector3 PostDir(int k, float t) { PostAB(k, t, out float a, out float b); return FrameDir(strokes[k][1], a, b); }
            // 長間隔/第一刀之前/最後一刀之後: 後揮結束後就停在原地 (模板在 +0.4s 之後保持不變, 只有待機微動在晃),
            // 到下一刀的預揮視窗才開始動. 不再額外切換到"休息姿勢", 否則空檔裡會多出一次上下襬動
            Vector3 ViaRest(int kPost, int kPre, float t)
            {
                Vector3 f = kPost >= 0 ? PostDir(kPost, t) : PreDir(kPre, t);
                if (kPre >= 0)
                {
                    float wPre = BotPlayMath.SmoothStep((t - (sStart[kPre] - PreWindow(kPre) - RestFade)) / RestFade);
                    if (wPre > 0f) f = SlerpVia(f, PreDir(kPre, t), wPre, v[strokes[kPre][0]]);
                }
                return f.normalized;
            }
            int lastK = -1; Vector3 lastC = Vector3.zero; float lastT = 0f;   // DirAt 上一次的控制點 (同一個間隔內保持連續; 關鍵幀按時間順序算)
            Vector3 DirAt(float t)
            {
                if (t <= sStart[0]) return ViaRest(-1, 0, t);
                if (t >= sEnd[m - 1]) return ViaRest(m - 1, -1, t);
                int k = 0;
                { int lo = 0, hi = m - 1; while (lo < hi) { int mid = (lo + hi + 1) >> 1; if (sEnd[mid] <= t) lo = mid; else hi = mid - 1; } k = lo; }
                if (sStart[k + 1] - sEnd[k] > RestGap) return ViaRest(k, k + 1, t);
                int nextS = strokes[k + 1][0];
                PostAB(k, t, out float pa, out float pb);
                Vector3 fPost = FrameDir(strokes[k][1], pa, pb);
                PreAB(k + 1, t, out float qa, out float qb);
                // 上一筆的後揮模板 和 下一筆的預揮模板 描述的是同一段真人動作, 直接在指向上球面插值.
                // (離線對比真人 replay: 原本在下一筆座標系裡對角度插值, tech 常見的 90° 轉向在中段會偏 89°;
                //  直接球面插值後中段誤差降到約 30°, 和真人自己兩次遊玩之間的差異相當)
                float u = (t - sEnd[k]) / Mathf.Max(1e-4f, sStart[k + 1] - sEnd[k]);
                if (hardStroke[k + 1]) u = Mathf.Min(1f, u * 2f);
                float w = BotPlayMath.SmoothStep((u - BlendDelay) / (1f - BlendDelay));
                // 收勢和預揮的夾角在間隔中途可能跨過 180° (例如連續下切: 收勢朝後下方, 預揮從後上方來),
                // 最短弧的中點會一下從前方換到後方, 劍一幀內翻過去 (ranked 批次: 一幀 25~30 m/s).
                // 所以插值經過的中間點 (控制點) 跨關鍵幀記住, 每秒最多轉 RouteTurnRate 度, 換邊時是平滑地繞過去.
                // 控制點跟得上時就是原本的最短弧
                Vector3 fPre = FrameDir(nextS, qa, qb);
                float u0 = (t - sEnd[k]) / Mathf.Max(1e-4f, sStart[k + 1] - sEnd[k]);
                if ((Legacy & 4) != 0) return WithTurn(k, u0, Vector3.Slerp(fPost, fPre, w).normalized);
                Vector3 a0 = fPost.normalized, b0 = fPre.normalized;
                // 目標控制點 = 最短弧的中點 (前方是炸彈飛來的方向, 不刻意從前面繞; 真人的模板本來就多半從後方 / 側面接過去).
                // 兩端幾乎相反時中點不穩定: 沿用上一幀的控制點
                Vector3 target = a0 + b0;
                if (target.sqrMagnitude > 0.04f) target.Normalize();
                else if (lastK == k) target = lastC;
                else { Vector3 ab0 = a0 - b0; target = Vector3.Cross(ab0, Vector3.right); target = target.sqrMagnitude > 1e-8f ? target.normalized : Vector3.up; }
                Vector3 c = target;
                if (lastK == k)
                {
                    Vector3 ab = a0 - b0;
                    c = lastC;
                    if (ab.sqrMagnitude > 1e-8f) { Vector3 uu = ab.normalized; c -= uu * Vector3.Dot(c, uu); }   // 控制點要和兩端等距
                    c = c.sqrMagnitude > 1e-8f ? c.normalized : target;
                    float ang = Vector3.Angle(c, target), step = RouteTurnRate * Mathf.Max(0f, t - lastT);
                    if (ang > step && ang > 1e-3f)
                    {
                        Vector3 ax = Vector3.Cross(c, target);
                        c = ax.sqrMagnitude > 1e-10f ? Quaternion.AngleAxis(step, ax.normalized) * c : c;
                    }
                    else c = target;
                }
                lastK = k; lastC = c; lastT = t;
                Vector3 r = Vector3.Slerp(Vector3.Slerp(a0, c, w), Vector3.Slerp(c, b0, w), w).normalized;
                if (DebugKeysTo > DebugKeysFrom && t >= DebugKeysFrom && t <= DebugKeysTo)
                    Plugin.Log?.Info($"dirat {(isLeft ? "L" : "R")} t={t:F4} k={k} post=({pa:F1},{pb:F1}) pre=({qa:F1},{qb:F1}) w={w:F2} c={c} target={target} r={r}");
                return WithTurn(k, u0, r);
            }

            // 來回揮的折返: 去和回至少隔開 LoopWidth (固定的弧, 每一刀一樣), 再加一點真人的折返軌跡 (每次抽不同的一條). 重做 / 保守切法的刀不加
            for (int k = 0; k + 1 < m; k++)
            {
                float gap = sStart[k + 1] - sEnd[k];
                if (relNext[k] != SwingTemplates.RelBack || gap > TurnMaxGap || safeStroke[k] || safeStroke[k + 1] || Amp(k) < 1f || Amp(k + 1) < 1f) continue;
                int ia = strokes[k][1], ib = strokes[k + 1][0];
                Vector3 nn = (Vector3.Cross(v[ia], dir[ia]).normalized - Vector3.Cross(v[ib], dir[ib]).normalized).normalized;
                float ease = BotPlayMath.SmoothStep((gap - 0.08f) / 0.12f);
                // 去 (1/4 處) 和回 (3/4 處) 在側向上差幾度. 兩刀在不同欄時本來就隔得開, 不用再加
                float Off(float u) => Mathf.Asin(Mathf.Clamp(Vector3.Dot(DirAt(sEnd[k] + u * gap), nn), -1f, 1f)) * Mathf.Rad2Deg;
                float sep = Off(0.25f) - Off(0.75f), want = LoopWidth * ease;
                // 本來就偏一邊的照原來那邊; 幾乎重疊的照真人的習慣: 去的時候靠外側, 回來靠內側 (左右揮: 去的時候靠下)
                float outward = Mathf.Abs(nn.x) > 0.3f ? (isLeft ? -nn.x : nn.x) : -nn.y;
                float sgn = Mathf.Abs(sep) > 2f ? Mathf.Sign(sep) : outward >= 0f ? 1f : -1f;
                var pick = new SwingTemplates.TurnPick { on = true, normal = nn, calm = Mathf.Min(0.35f, TurnCalm / gap), scale = TurnScale * ease, loop = Mathf.Abs(sep) < want ? 0.5f * (want * sgn - sep) : 0f };
                pick.group = TurnScale > 0f ? SwingTemplates.Turn(SwingTemplates.DirKey(dir[ia], isLeft), gap) : null;
                if (pick.group != null) pick.pick = new System.Random(unchecked(Mathf.RoundToInt(notes[ia].time * 1000f) * 733 ^ (isLeft ? 59 : 61))).Next(pick.group.along.Length);
                turn[k] = pick;
            }
            lastK = -1; lastC = Vector3.zero; lastT = 0f;

            // 關鍵幀時刻: 均勻網格 (筆畫內部除外) + 命中幀 + 每筆一個結束幀
            var keyTimes = new List<(float t, byte tag)>();
            for (int k = 0; k < m; k++)
            {
                for (int i = strokes[k][0]; i <= strokes[k][1]; i++) keyTimes.Add((hitT[i], (byte)1));
                float nextT = k + 1 < m ? sStart[k + 1] : sEnd[k] + 1f;
                keyTimes.Add((sEnd[k] + Mathf.Min(0.1f, 0.4f * (nextT - sEnd[k])), (byte)2));
            }
            {
                float g0 = sStart[0] - LeadInTime - 0.7f, g1 = sEnd[m - 1] + 1.0f;
                int k = 0;
                for (float t = g0; t <= g1; t += TrackStep)
                {
                    while (k < m && sEnd[k] < t - 2e-3f) k++;
                    if (k < m && t > sStart[k] - 2e-3f && t < sEnd[k] + 2e-3f) continue;   // 筆畫內部 / 命中幀附近
                    keyTimes.Add((t, (byte)0));
                }
            }
            keyTimes.Sort((x, y) => x.t != y.t ? x.t.CompareTo(y.t) : y.tag.CompareTo(x.tag) * -1);

            {
                int hi = 0;
                for (int j = 0; j < keyTimes.Count; j++)
                {
                    var (t, tag) = keyTimes[j];
                    if (tag == 0 && j > 0 && Mathf.Abs(keyTimes[j - 1].t - t) < 2e-3f) continue;
                    Quaternion q = tag == 1 ? hitQ[hi++] : HumanModel.Compose(DirAt(t), 0f);
                    if (tag == 0) Add(track, t, q); else AddTagged(track, t, q, tag);
                }
            }

            // ---------- 4.5 躲炸彈: 只改非命中幀, 命中幀原樣保留 ----------
            if (bombs != null && bombs.Count > 0)
            {
                int found = 0;
                BombAvoider.SafeHits.Clear(); BombAvoider.HardHits.Clear();
                if (SafeNotes.Count > 0) for (int i = 0; i < n; i++) if (SafeNotesHard.Contains(notes[i])) BombAvoider.HardHits.Add(hitT[i]); else if (SafeNotes.Contains(notes[i])) BombAvoider.SafeHits.Add(hitT[i]);
                for (int pass = 0; pass < 2; pass++)
                {
                    int c = BombAvoider.Apply(track, notes, bombs, wristPos, isLeft);
                    if (pass == 0) found = c;
                    if (c == 0) break;
                }
                int hitLeft, nearLeft;
                BombAvoider.CountRemaining(track, bombs, wristPos, isLeft, out hitLeft, out nearLeft);
                Plugin.Log?.Info(string.Format("[BombAvoider v6] hand={0} notes={1} bombs={2} hitZ={3} speed={4} len={5} 需躲避={6} 躲避后: 仍会撞={7} 仍过近={8}",
                    isLeft ? "L" : "R", n, bombs.Count, BombAvoider.BombHitZ, BombAvoider.BombSpeed, BombAvoider.SaberLen, found, hitLeft, nearLeft));
            }
            else
            {
                Plugin.Log?.Warn("[BombAvoider v6] 传进来的 bombs 是空的, 所以没有执行躲避! 检查调用方有没有把炸弹解析/传入。");
            }

            if (DebugKeysTo > DebugKeysFrom)
                foreach (var key in track)
                    if (key.t >= DebugKeysFrom && key.t <= DebugKeysTo)
                    {
                        var f = key.q * Vector3.forward;
                        Plugin.Log?.Info($"key {(isLeft ? "L" : "R")} t={key.t:F4} tag={key.tag} f=({f.x:F2},{f.y:F2},{f.z:F2})");
                    }

            // 每一筆的預揮 (上一筆結束 -> 這一筆命中前) 劍身最深進到頭心多少 (米, 靜止站姿的頭)
            {
                headPen = new float[n]; preTravel = new float[n];
                Vector3 lastF = Vector3.zero;
                Vector3 hc = HumanModel.HeadBase - new Vector3(0f, 0f, MotionGenerator.HeadCenterBack);
                int k = 0;
                foreach (var key in track)
                {
                    while (k < m && key.t > sStart[k] - 0.01f) k++;
                    if (k == 0 || k >= m || key.t <= sEnd[k - 1] + 0.01f) { lastF = Vector3.zero; continue; }
                    Vector3 f = HumanModel.LimitForward(isLeft, key.q * Vector3.forward);   // 之後 PoseCalculator 會套指向限位
                    if (lastF != Vector3.zero) preTravel[strokes[k][0]] += Vector3.Angle(lastF, f);
                    lastF = f;
                    Vector3 w = HumanModel.WristForDir(isLeft, f);
                    Vector3 hv = hc - w;
                    float along = Vector3.Dot(hv, f);
                    if (along <= 0f || along >= 1.6f) continue;
                    float pen = MotionGenerator.HeadClear - (hv - f * along).magnitude;
                    int i0 = strokes[k][0];
                    if (pen > headPen[i0]) headPen[i0] = pen;
                }
            }

            // 加密/偏移會改變下標, 所以按 tag 重新定位命中幀和每筆結束幀
            {
                int hi = 0, si = 0;
                for (int idx = 0; idx < track.Count; idx++)
                {
                    if (track[idx].tag == 1) hitIdx[hi++] = idx;
                    else if (track[idx].tag == 2)
                    {
                        int e = strokes[si++][1];
                        endQ[e] = track[idx].q;
                        endT[e] = track[idx].t;
                    }
                }
            }

            // ---------- 5. 把軌道切回每個音符 ----------
            for (int i = 0; i < n; i++)
            {
                int from = (i == 0) ? 0 : hitIdx[i - 1] + 1;
                int to = hitIdx[i];
                var keys = track.GetRange(from, to - from + 1).ToArray();

                var sw = new NoteSwingData
                {
                    time = hitT[i],
                    tStart = keys[0].t,
                    tEnd = endT[i],
                    startPose = keys[0].q,
                    hitPose = hitQ[i],
                    endPose = endQ[i],
                    isChainedWithPrev = chained[i],
                    target = aim[i],
                    note = notes[i],
                    noteCenter = center[i],
                    cutDirection = noArrows ? (int)NoteCutDirection.Any : (int)notes[i].cutDirection,
                    swingDir = (dir[i] - v[i] * Vector3.Dot(dir[i], v[i])).normalized,
                    keys = keys,
                    tail = null
                };
                if (i == n - 1)
                {
                    int tf = hitIdx[i] + 1;
                    sw.tail = (tf < track.Count) ? track.GetRange(tf, track.Count - tf).ToArray() : new PoseKey[0];
                }
                result.Add(sw);
            }

            return result;
        }

        // ================= 切擊習慣 =================
        public static bool CutHabits = true;   // debug: false = 方塊時間命中、瞄準中心 (舊版)
        /// <summary>
        /// 切點偏離方塊中心的個人習慣要保留多少 (1 = 照模型, 0 = 瞄準正中心). 預設 0: 準度用生成器的極限, 不照個人習慣 (使用者 12/13 決定).
        /// 抽樣照做, 讓其他隨機數 (深度等) 不變. ApModelTool generate --cut-offset 1 可以生成照習慣的版本
        /// </summary>
        public static float CutOffsetScale = 0f;
        public static float MinDepth = 0.8f, MinStackDepth = 1.4f;   // 切的時候方塊至少離多遠 (米): 單塊 / 一刀好幾塊
        /// <summary>
        /// 方塊中心在 note.time 時的 z (米). 原本用炸彈的 0.72, 但方塊不一樣: 本人 12 份回放的切點 z = 0.88~0.90 + NJS × (方塊時間 - 切的時間),
        /// 用伺服器重算 bot 115 E+ 的切面距離校準, 0.90 最吻合 (本機算的和伺服器平均差 0.7 cm). 用 0.72 的話瞄準點比方塊近 0.14~0.17 m, 劍身斜著指過去, 切面偏離真正的中心幾公分
        /// (伺服器準度 11.9/15, 本機以為 14.9)
        /// </summary>
        public static float NoteZ0 = 0.90f;
        /// <summary>一刀切好幾塊時, 劍掃過去的角速度 (度/秒): 幾乎同時的方塊照夾角錯開命中時間</summary>
        public static float SweepRate = 1500f;
        const float SweepEarly = 0.6f, MaxSweepLead = 0.10f;   // 攤開的時間往前的比例; 第一塊最多提早這麼久 (秒)
        const float SweepAcross = 0.85f;                       // 兩塊的連線和揮的方向幾乎垂直 (連線在切面法線上的分量超過這個): 不攤開
        /// <summary>
        /// 按模型的 style.cuts 決定每一刀: 命中時間 hitT (提早切), 方塊在那時的中心 center, 劍要穿過的點 aim (中心 - 偏移 × 法線).
        /// 同一筆 (一刀連打) 用同一個深度和偏移. 深度相鄰兩筆照模型的相關係數連續變化 (高斯 copula, AR(1)).
        /// 抽樣的種子只看這隻手的音符, 同一張譜每次生成結果一樣.
        /// </summary>
        static void PlanCutHabits(List<NoteData> notes, List<int[]> strokes, Vector3[] axis, bool isLeft, bool noArrows,
                                  float[] hitT, Vector3[] center, Vector3[] aim)
        {
            int n = notes.Count;
            var cs = CutHabits ? ModelManager.Current?.style?.cuts : null;
            int h = isLeft ? 0 : 1;
            if (cs == null || cs.depth == null || cs.depth.Length < 2 || cs.depth[h] == null || BombAvoider.BombSpeed <= 0f)
            {
                for (int i = 0; i < n; i++) { hitT[i] = notes[i].time; center[i] = aim[i] = BotPlayMath.GetNotePos(notes[i]); }
                return;
            }
            uint seed = isLeft ? 0x9E3779B9u : 0x85EBCA6Bu;
            foreach (var note in notes) seed = seed * 16777619u ^ (uint)Mathf.RoundToInt(note.time * 1000f) ^ (uint)note.lineIndex * 31u;
            var rng = new System.Random((int)seed);
            float rho = Mathf.Clamp(cs.depthCorr, 0f, 0.95f);
            double zPrev = Gauss(rng);
            float prevEnd = float.NegativeInfinity;
            foreach (var st in strokes)
            {
                int i0 = st[0], i1 = st[1];
                double z = rho * zPrev + Math.Sqrt(1 - rho * rho) * Gauss(rng); zPrev = z;
                float depth = cs.Sample(cs.depth[h], 0.5f + ((float)NormalCdf(z) - 0.5f) * CutSpread);
                // 一刀切好幾塊 (疊塊 / 斜對角) 時方塊離得越近, 從手腕看兩塊的夾角越大, 劍要在同一瞬間掃過去 (ranked 批次: 深度 0.8 m 時劍速 90 m/s).
                // 這時至少在 MinStackDepth 切 (接近舊版固定的 1.5 m); 單塊也不要近過 MinDepth
                bool multi = false; for (int i = i0 + 1; i <= i1; i++) if (Vector3.Distance(BotPlayMath.GetNotePos(notes[i]), BotPlayMath.GetNotePos(notes[i0])) > 0.3f) { multi = true; break; }
                depth = Mathf.Max(depth, multi ? MinStackDepth : MinDepth);
                float lead = Mathf.Clamp((depth - BombAvoider.BombHitZ) / BombAvoider.BombSpeed, -0.05f, 0.15f);
                bool safe = false; for (int i = i0; i <= i1; i++) if (SafeNotes.Contains(notes[i])) { safe = true; break; }
                if (safe) lead = 0f;
                // 筆畫之間不能因為各自提早不同而順序顛倒 (留 5 ms)
                if (notes[i0].time - lead < prevEnd + 0.005f) lead = notes[i0].time - prevEnd - 0.005f;
                depth = BombAvoider.BombHitZ + lead * BombAvoider.BombSpeed;
                int cd = noArrows ? 8 : Mathf.Clamp((int)notes[i0].cutDirection, 0, 8);
                float[] table = cs.offset != null && h * 9 + cd < cs.offset.Length ? cs.offset[h * 9 + cd] : null;
                if (table == null) table = cs.offsetAll?[h];
                float off = cs.Sample(table, (float)rng.NextDouble()) * CutOffsetScale;
                Vector3 wb = isLeft ? BotPlayMath.LeftWristBase : BotPlayMath.RightWristBase;
                // 一刀切好幾塊而且離得遠 (疊塊 / 滑塊; 4 塊只差 14 ms, 從手腕看橫跨 120°): 劍不能同一瞬間指著兩個地方, 照方塊時間切的話
                // 劍會先停在第一塊旁邊等, 再一瞬間掃過去 (前揮斷掉, 6000°/s). 真人是順順掃過去: 前面的早一點切、後面的晚一點切.
                // 照掃劍的速度 SweepRate 把時間攤開, 多出來的時間 SweepEarly 往前、其餘往後
                hitT[i0] = 0f;
                for (int i = i0 + 1; i <= i1; i++)
                {
                    Vector3 pa = BotPlayMath.GetNotePos(notes[i - 1]), pb = BotPlayMath.GetNotePos(notes[i]);
                    // 只算沿著揮的方向的部分: 左右並排兩塊同時往上切時, 劍要從中間一次帶過, 攤開會變成橫移 (方向錯)
                    float across = (pb - pa).sqrMagnitude > 1e-6f ? Mathf.Abs(Vector3.Dot((pb - pa).normalized, axis[i])) : 1f;
                    float need = across < SweepAcross ? Vector3.Angle(pa - wb, pb - wb) * Mathf.Sqrt(1f - across * across) / SweepRate : 0f;
                    hitT[i] = Mathf.Max(hitT[i - 1] + need, notes[i].time - notes[i0].time);   // 先放 "第一塊之後多久"
                }
                float extra = hitT[i1] - (notes[i1].time - notes[i0].time), start = notes[i0].time - lead;
                if (extra > 0f && !safe) start -= Mathf.Clamp(extra * SweepEarly, 0f, Mathf.Max(0f, Mathf.Min(start - prevEnd - 0.005f, MaxSweepLead - lead)));
                for (int i = i0; i <= i1; i++)
                {
                    hitT[i] += start;
                    float li = notes[i].time - hitT[i];
                    // 深度習慣 (depth) 是照訓練器的 0.72 + NJS × 提早 換算的, 只用來決定提早多少; 方塊實際的位置要用 NoteZ0
                    Vector3 c = BotPlayMath.GetNotePos(notes[i]); c.z = NoteZ0 + li * BombAvoider.BombSpeed;
                    center[i] = c;
                    Vector3 nc = axis[i] * CutStyle.CanonSign(axis[i].x, axis[i].y, !isLeft);
                    aim[i] = c - nc * off;
                }
                prevEnd = hitT[i1];
            }
        }

        static double Gauss(System.Random r)
        {
            double u1 = 1.0 - r.NextDouble(), u2 = r.NextDouble();
            return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        }

        static double NormalCdf(double x)
        {
            // Abramowitz-Stegun 7.1.26
            double t = 1.0 / (1.0 + 0.3275911 * Math.Abs(x) / Math.Sqrt(2));
            double y = 1.0 - (((((1.061405429 * t - 1.453152027) * t) + 1.421413741) * t - 0.284496736) * t + 0.254829592) * t * Math.Exp(-x * x / 2);
            return x >= 0 ? 0.5 * (1 + y) : 0.5 * (1 - y);
        }

        // ================= 取樣 =================
        public static Quaternion SampleHandRotation(float t, List<NoteSwingData> swings, List<NoteData> bombs, bool isLeft)
        {
            if (swings == null || swings.Count == 0) return BotPlayMath.PoseUp;

            // 二分: 第一個 命中時刻 >= t 的音符
            int lo = 0, hi = swings.Count - 1, idx = swings.Count;
            while (lo <= hi)
            {
                int mid = (lo + hi) >> 1;
                if (HitKey(swings[mid]).t >= t) { idx = mid; hi = mid - 1; }
                else lo = mid + 1;
            }

            if (idx == swings.Count)
            {
                var last = swings[swings.Count - 1];
                return SampleSeq(HitKey(last), last.tail, t);
            }

            var cur = swings[idx];
            if (idx == 0) return SampleSeq(cur.keys[0], cur.keys, t);
            return SampleSeq(HitKey(swings[idx - 1]), cur.keys, t);
        }

        // ================= 工具 =================

        /// <summary>notes[i0..i1] (同一刀) 算不算長串: 普通方塊 (不含鏈條切片) 至少 HandMotionContext.StripMinNotes 個</summary>
        internal static bool IsStrip(List<NoteData> notes, int i0, int i1)
        {
            int c = 0;
            for (int i = i0; i <= i1; i++) if (notes[i].gameplayType != NoteData.GameplayType.BurstSliderElement) c++;
            return c >= HandMotionContext.StripMinNotes;
        }

        /// <summary>
        /// 方向的球面插值, 但兩端幾乎相反時固定從 hint (朝方塊的方向, 也就是身體前方) 那側繞過去.
        /// 直接 Slerp 在兩端接近 180° 時, 路徑平面由叉積決定, 兩端稍微動一下平面就整個翻過去,
        /// 劍會在一幀內從背後跳到前面 (ranked 批次測試裡手速 40~60 m/s 的瞬移都是這個).
        /// 做法: 球面二次 Bézier, 控制點 = a + b (+ 夾角大時加上 hint). 控制點在測地線中點時和 Slerp 完全一樣.
        /// </summary>
        internal static Vector3 SlerpVia(Vector3 a, Vector3 b, float w, Vector3 hint)
        {
            a.Normalize(); b.Normalize();
            if (!ViaControl(a, b, hint, out Vector3 c)) return Vector3.Slerp(a, b, w).normalized;
            return Vector3.Slerp(Vector3.Slerp(a, c, w), Vector3.Slerp(c, b, w), w).normalized;
        }

        /// <summary>SlerpVia 的控制點 (a, b 為單位向量). 夾角不大時回傳 false (直接 Slerp 就好)</summary>
        internal static bool ViaControl(Vector3 a, Vector3 b, Vector3 hint, out Vector3 c)
        {
            c = Vector3.zero;
            float dot = Vector3.Dot(a, b);
            float g = BotPlayMath.SmoothStep((ViaDotStart - dot) / (ViaDotStart + 1f));   // dot >= ViaDotStart 時 0, dot = -1 時 1
            if (g <= 0f) return false;
            Vector3 ab = a - b;
            Vector3 h = hint;
            if (ab.sqrMagnitude > 1e-6f) { Vector3 u = ab.normalized; h -= Vector3.Dot(h, u) * u; }   // 只取和兩端連線垂直的部分
            if (h.sqrMagnitude < 1e-4f) h = Vector3.Cross(ab, Vector3.right);
            c = a + b + h.normalized * (g * 1.5f);
            if (c.sqrMagnitude < 1e-6f) return false;
            c.Normalize();
            return true;
        }
        const float ViaDotStart = -0.5f;   // 夾角超過 120° 才開始偏向 hint 那側
        public static int Legacy = 0;   // debug: 位元 1 = 關鍵幀用 Quaternion.Slerp, 2 = 躲炸彈過渡不繞前方, 4 = 收勢->預揮 直接 Slerp
        public static float StripSwingAmp = 0.3f;   // 長串頭尾的預揮 / 收勢幅度 (相對一般模板)
        // 舊模型 (訓練器 v7 以前) 收勢的縮放: 模板照原樣時收勢約 120°, 真人約 76°: tech 轉向時劍甩過頭頂往後指, 下一刀只能從後面繞回來
        // (Zombies E+ 左手 ↑ 接 ←: 真人兩刀間轉 181°, 生成器 349°). 0.75: 繞圈大致消失, 分數少 0.3~0.5%; 0.6 少 0.7~1.2%.
        // 大的收勢才縮小, 剛切完那一段不動 (SoftShrink): 原本直接乘上去, 切中的那一瞬間劍速掉 25%, 看起來像揮到一半急停.
        // v8 的模型收勢是照下一刀分組學的, 轉向時本來就收得小, 不用縮
        public static float PostScale = 0.75f;
        const float ShrinkAt = 110f;   // 收勢這麼大時剛好縮成 PostScale 倍
        static float SoftShrink(float a)
        {
            if (PostScale >= 1f) return a;
            float k = (1f / (PostScale * PostScale) - 1f) / (ShrinkAt * ShrinkAt);
            return a / Mathf.Sqrt(1f + k * a * a);
        }
        // 每一刀之間的變化只放在折返的地方, 切中前後 (TurnCalm) 走同一條線
        public static float SwingVariation = 0.4f;   // 轉向 (不是來回揮) 時, 每一刀之間的變化照模型學到的幾倍 (0 = 每一刀都走中位數的路)
        public static float LeanVariation = 0.1f;    // 來回揮的傾斜, 每一刀之間的變化照幾倍
        public static float TurnCalm = 0.10f;        // 切中前後這麼久 (秒) 之內折返的變化還沒完全加進來
        public static float TurnScale = 0.35f;       // 來回揮的折返軌跡樣本照幾倍加: 每次折返稍微不同 (0.7 時分散程度和真人一樣, 切的路徑不夠穩)
        public static float LoopWidth = 12f;         // 來回揮時去和回的路徑至少隔開幾度 (劍尖約 20 公分): 走圓弧, 不原路折返
        const float TurnMaxGap = 1.2f;
        public static float RouteTurnRate = 900f;   // 收勢 -> 預揮 插值的中間點每秒最多轉幾度

        static PoseKey HitKey(NoteSwingData s)
        {
            return s.keys[s.keys.Length - 1];
        }

        /// <summary>
        /// 相鄰關鍵幀之間插值: 只讓劍尖沿大圓弧走 (滾轉從 a 平行搬運過去), 不用 b 的滾轉.
        /// 關鍵幀的滾轉是 Compose(指向, 0) 給的, 劍指向正後方附近時那個滾轉會突然翻 180°,
        /// 直接 Quaternion.Slerp 會讓劍尖在兩個關鍵幀之間甩出去 (ranked 批次測試裡一幀 150° 的跳動).
        /// 這裡只有指向會被用到 (扭轉之後換成真人模型的), 所以丟掉關鍵幀的滾轉沒有影響.
        /// </summary>
        internal static Quaternion KeySlerp(Quaternion a, Quaternion b, float u)
        {
            Vector3 fa = a * Vector3.forward, fb = b * Vector3.forward;
            if ((Legacy & 1) != 0 || Vector3.Dot(fa, fb) < -0.9f) return Quaternion.Slerp(a, b, u);   // 關鍵幀間隔很短, 不會出現
            return Quaternion.Slerp(a, Quaternion.FromToRotation(fa, fb) * a, u);
        }

        static Quaternion SampleSeq(PoseKey prev, PoseKey[] keys, float t)
        {
            if (keys == null || keys.Length == 0) return prev.q;
            PoseKey a = prev;
            for (int i = 0; i < keys.Length; i++)
            {
                PoseKey b = keys[i];
                if (t <= b.t)
                {
                    float d = b.t - a.t;
                    if (d <= 1e-6f) return b.q;
                    return KeySlerp(a.q, b.q, Mathf.Clamp01((t - a.t) / d));
                }
                a = b;
            }
            return a.q;
        }

        // 緩動: 預揮用 cos, 後揮用 sin -> 命中處速度最快, 兩端(揮到最遠處)速度為 0,
        // 來回揮的折返點不會再出現"速度瞬間反向"的頓挫感 (原本遠端還保留 0.75 倍速度)

        // 在切割平面內, 繞 axis 從命中姿態旋轉 theta 度. 不用 LookRotation, 避免豎直時 roll 翻轉
        static Quaternion PoseAt(Vector3 axis, Quaternion hit, float theta)
        {
            return Quaternion.AngleAxis(theta, axis) * hit;
        }

        static void AddTagged(List<PoseKey> tr, float t, Quaternion q, byte tag)
        {
            Add(tr, t, q);
            MarkLast(tr, tag);
        }

        static void MarkLast(List<PoseKey> tr, byte tag)
        {
            PoseKey k = tr[tr.Count - 1];
            k.tag = tag;
            tr[tr.Count - 1] = k;
        }

        static void Add(List<PoseKey> tr, float t, Quaternion q)
        {
            if (tr.Count > 0 && t <= tr[tr.Count - 1].t + 1e-4f) t = tr[tr.Count - 1].t + 1e-4f; // 時間嚴格遞增
            tr.Add(new PoseKey(t, q));
        }

        // 從當前最後一幀過渡到 target(時刻 tTarget): 先停靠, 臨近時再用 SmoothStep 平滑復位
        static void Connect(List<PoseKey> tr, float tTarget, Quaternion target)
        {
            PoseKey from = tr[tr.Count - 1];
            float dur = Mathf.Min(MaxConnectTime, tTarget - from.t);
            if (dur <= 0.004f) return;

            float t0 = tTarget - dur;
            if (t0 > from.t + 1e-3f) Add(tr, t0, from.q);
            // 復位用"劍尖走最短大圓弧"(AimSlerp), 不能用 Quaternion.Slerp:
            // 起點(上一刀後揮)和終點(下一刀預揮)的切割平面不同, 整體旋轉差可達 170°+,
            // 四元數 Slerp 會讓劍尖從正後方(z≈-0.9)繞過去, 看起來像往後轉了一圈
            const int steps = 8;
            for (int j = 1; j < steps; j++)
            {
                float u = j / (float)steps;
                Add(tr, t0 + dur * u, BombAvoider.AimSlerp(from.q, target, BotPlayMath.SmoothStep(u)));
            }
        }

        // NA 模式的方向/分組規劃 —— 只用普通模式已有的常量, 沒有新增任何閾值:
        //  1) 這一刀的方向和普通點塊一樣: 第一刀向下, 之後和上一刀反向(上下交替)
        //  2) 下一個方塊並進同一刀的條件, 和普通模式"一刀連打"的判定一致:
        //       間隔 <= ForceChainGap 或 <= DotChainGap -> 直接併入 (疊塊)
        //       間隔 <= ChainGap 且 "方向一致" -> 併入
        //     這裡的"方向一致"= 前後兩塊的連線方向 和 這一刀的切割方向 的點積 >= ChainAlign
        //     (普通模式是比較兩塊的箭頭方向, NA 沒有箭頭, 就用"這一刀要走的方向"代替)
        static void PlanNoArrowStrokes(List<NoteData> notes, Vector3[] dir, bool[] chained)
        {
            int n = notes.Count;
            Vector3 prevDir = Vector3.up;   // 初始劍向上, 所以第一刀是"和上一刀反向"= 向下

            int s = 0;
            while (s < n)
            {
                Vector3 d = prevDir.y > 0f ? Vector3.down : Vector3.up;

                int e = s;
                while (e + 1 < n)
                {
                    float gap = notes[e + 1].time - notes[e].time;
                    bool join;
                    if (gap <= ForceChainGap || gap <= DotChainGap) join = true;
                    else if (gap <= ChainGap)
                    {
                        Vector3 delta = BotPlayMath.GetNotePos(notes[e + 1]) - BotPlayMath.GetNotePos(notes[e]);
                        delta.z = 0f;
                        float dist = delta.magnitude;
                        join = dist >= 0.05f && Vector3.Dot(d, delta / dist) >= ChainAlign;
                    }
                    else join = false;

                    if (!join) break;
                    e++;
                }

                for (int k = s; k <= e; k++)
                {
                    dir[k] = d;
                    chained[k] = k > s;
                }
                prevDir = d;
                s = e + 1;
            }
        }

        // 點塊方向的全域性規劃 (動態規劃 / Viterbi):
        //   每個點塊的候選方向 = 上/下 (按真人習慣略微外傾) + 左右/斜向 (有額外代價, 只在滑塊等場合才划算);
        //   箭頭塊只有自己的方向.
        //   相鄰兩刀: 反向(來回揮) 代價 0; 同向需要復位, 間隔越短代價越高 (ResetScale/ResetTau/ResetBase);
        //   疊塊/滑塊(間隔極短或沿上一刀方向排列) 同向代價 0.
        // 這樣一整串點塊會從後面的箭頭倒推起始方向, 必要時在長間隔處復位 —— 和真人一樣.
        // 點塊方向要看炸彈: 預揮從反方向過來、收勢往揮的方向走, 路上有炸彈就不選這個方向.
        // 例: Extra Credit on the Chromosome Test! (Hard 113s) 左手點塊在最下排兩側輪流, 中間夾著下排炸彈:
        // 真人兩次都是每一刀往下砍再從上面繞回來 (炸彈重置), 原本的規劃照節奏上下交替, 往上揮時會從炸彈那排穿過去
        public static float DotBombApproach = 0.45f;   // 預揮 / 收勢時劍指向 方塊 ∓ 方向 * 這個距離 (米)
        public static float DotBombCost = 6f;          // 路上會撞到炸彈的代價 (要大過兩次同向重置 ~3.6: 寧可重置也不穿過炸彈)
        // 點塊的切割角度 (偏離正上 / 正下, 往外為正, 度) = 常數 + 前一塊 -> 這塊 / 這塊 -> 下一塊 的位移 (米) 的線性組合.
        // 真人 150 份回放 / 7026 個點塊: 只有 63% 在正上下 20° 以內, 23% 斜超過 35°; 最主要是順著從上一塊過來的方向斜
        // (每橫移 1 m 斜約 25°). 往上的平均還往外 18°. 擬合 R2 0.36~0.39, 殘差中位 11~12°
        public static bool DotFlow = true;
        static readonly float[] DotFlowUpDefault = { 17.9f, 25.5f, -2.1f, -10.7f, 4.6f };     // 常數, dx_prev, dx_next, dy_prev, dy_next (作者的資料)
        static readonly float[] DotFlowDownDefault = { -3.7f, 25.0f, -7.4f, -4.7f, 0.8f };
        static Core.DotStyle DotStyleNow => ModelManager.Current?.style?.dots;
        static float[] DotFlowUp => DotStyleNow?.flowUp?.Length == 5 ? DotStyleNow.flowUp : DotFlowUpDefault;
        static float[] DotFlowDown => DotStyleNow?.flowDown?.Length == 5 ? DotStyleNow.flowDown : DotFlowDownDefault;

        // 點塊和所在排不符的代價: 模型有每排往下揮的比例 p 時 = DotLayerK * |logit(p)|, 罰少數的那個方向;
        // 作者 (下 89% / 中 28% / 上 7% 往下) 換算出來約 0.54 / 0.24 / 0.67, 和原本手調的 0.6 / 0.24 / 0.6 一樣
        public const float DotLayerK = 0.26f;
        static float DotLayerPenalty(int layer, float y)
        {
            var sh = DotStyleNow?.downShare;
            if (sh == null || sh.Length != 3 || layer < 0 || layer > 2 || sh[layer] < 0f)
                return DotLayerPref * (layer == 0 ? Mathf.Max(0f, y) : layer == 2 ? Mathf.Max(0f, -y) : 0.4f * Mathf.Max(0f, -y));
            float p = Mathf.Clamp(sh[layer], 0.03f, 0.97f);
            float k = DotLayerK * Mathf.Abs(Mathf.Log(p / (1f - p))) * DotLayerPref / 0.6f;
            return p >= 0.5f ? k * Mathf.Max(0f, y) : k * Mathf.Max(0f, -y);   // 多半往下 -> 罰往上; 多半往上 -> 罰往下
        }
        public const float DotFlowMax = 50f;
        public static float DotFlowScale = 0.85f;   // 整體縮放: 生成後實際的角度會被模板 / 平滑放大一點; 0.85 時偏離正上下的分佈最接近真人 (中位 14° vs 13°)

        static float DotFlowAngle(List<NoteData> notes, int i, bool up, bool isLeft)
        {
            float m = isLeft ? -1f : 1f;
            Vector2 P(NoteData n) { Vector2 g = BotPlayMath.NoteGrid(n); return new Vector2(m * (g.x - 1.5f) * 0.6f, g.y * 0.53f); }
            Vector2 p1 = P(notes[i]);
            Vector2 dp = i > 0 ? p1 - P(notes[i - 1]) : Vector2.zero;
            Vector2 dn = i + 1 < notes.Count ? P(notes[i + 1]) - p1 : Vector2.zero;
            var w = up ? DotFlowUp : DotFlowDown;
            return Mathf.Clamp(DotFlowScale * (w[0] + w[1] * dp.x + w[2] * dn.x + w[3] * dp.y + w[4] * dn.y), -DotFlowMax, DotFlowMax);
        }

        public static float DotLayerPref = 0.6f;       // 點塊方向和所在排不符 (下排往上 / 上排往下) 的代價
        public static float DebugKeysFrom, DebugKeysTo;   // debug: 印出這段時間內的關鍵幀指向
        public static bool DebugDots = false;        // debug: 印出點塊各方向的炸彈代價

        static Vector3[] PlanDotDirections(List<NoteData> notes, bool isLeft, List<NoteData> bombs = null, Vector3 wrist = default)
        {
            int n = notes.Count;
            var cand = new List<Vector3>[n];
            var prior = new List<float>[n];
            float upTilt = (isLeft ? -10f : 5f) * Mathf.Deg2Rad;    // 真人點塊上挑略往外
            float downTilt = (isLeft ? 6f : 2f) * Mathf.Deg2Rad;
            for (int i = 0; i < n; i++)
            {
                cand[i] = new List<Vector3>(); prior[i] = new List<float>();
                if (HasDirection(notes[i])) { cand[i].Add(CutDir(notes[i])); prior[i].Add(0f); continue; }
                if (DotStackLine(notes, i, out Vector3 line))
                {
                    // 同時好幾顆點塊 (橫排 / 直排 / 斜排): 真人沿連線一刀貫穿每顆的中心. 豎著切橫排兩顆只會切到一顆的中心,
                    // 另一顆偏 0.4~0.6 m, 準度分 0 (Replay E+ 0:14). 往哪一頭揮交給後面的全域規劃 (前後刀順不順)
                    foreach (var v in new[] { line, -line })
                    {
                        cand[i].Add(v);
                        int layer = Mathf.Clamp(Mathf.RoundToInt(BotPlayMath.NoteGrid(notes[i]).y), 0, 2);
                        prior[i].Add(DotLayerPenalty(layer, v.y));
                    }
                }
                else if (DotFlow)
                {
                    // 點塊不必正上正下: 照真人的習慣順著手的移動斜著切 (DotFlowAngle)
                    float m = isLeft ? -1f : 1f;
                    float dUp = DotFlowAngle(notes, i, true, isLeft) * Mathf.Deg2Rad, dDown = DotFlowAngle(notes, i, false, isLeft) * Mathf.Deg2Rad;
                    cand[i].Add(new Vector3(m * Mathf.Sin(dDown), -Mathf.Cos(dDown), 0f)); prior[i].Add(0f);
                    cand[i].Add(new Vector3(m * Mathf.Sin(dUp), Mathf.Cos(dUp), 0f)); prior[i].Add(i == 0 ? 0.2f : 0f);
                }
                else
                {
                    cand[i].Add(new Vector3(Mathf.Sin(downTilt), -Mathf.Cos(downTilt), 0f)); prior[i].Add(0f);
                    cand[i].Add(new Vector3(Mathf.Sin(upTilt), Mathf.Cos(upTilt), 0f)); prior[i].Add(i == 0 ? 0.2f : 0f);
                }
                float dg = 0.7071f;
                if (cand[i].Count == 2 && !DotStackLine(notes, i, out _))
                {
                foreach (var v in new[] { Vector3.left, Vector3.right })
                { cand[i].Add(v); prior[i].Add(0.35f); }
                foreach (var v in new[] { new Vector3(-dg, dg, 0f), new Vector3(dg, dg, 0f), new Vector3(-dg, -dg, 0f), new Vector3(dg, -dg, 0f) })
                { cand[i].Add(v); prior[i].Add(0.25f); }

                // 按所在的排偏好方向: 真人點塊 最下排 90% 往下揮 (上下交替的串 99%), 最上排 94% 往上, 中間排 75% 往上.
                // 原本上下兩個方向代價一樣, 一整串只靠後面的箭頭決定起始方向, 會變成下排往上揮、上排往下揮
                {
                    int layer = Mathf.Clamp(Mathf.RoundToInt(BotPlayMath.NoteGrid(notes[i]).y), 0, 2);
                    for (int k = 0; k < cand[i].Count; k++)
                        prior[i][k] += DotLayerPenalty(layer, cand[i][k].y);
                }
                }

                if (bombs != null && bombs.Count > 0)
                {
                    Vector3 p = BotPlayMath.GetNotePos(notes[i]);
                    float tPrev = i > 0 ? notes[i - 1].time : notes[i].time - 1f;
                    float tNext = i + 1 < n ? notes[i + 1].time : notes[i].time + 1f;
                    float a0 = Mathf.Max(tPrev + 0.05f, notes[i].time - 0.25f), a1 = notes[i].time - 0.03f;
                    float b0 = notes[i].time + 0.03f, b1 = Mathf.Min(tNext - 0.05f, notes[i].time + 0.20f);
                    for (int k = 0; k < cand[i].Count; k++)
                    {
                        Vector3 d = cand[i][k];
                        float pen = 0f;
                        if (a1 > a0) pen += BombAvoider.PoseBombCost(bombs, wrist, isLeft, p - d * DotBombApproach, a0, a1);
                        if (b1 > b0) pen += 0.5f * BombAvoider.PoseBombCost(bombs, wrist, isLeft, p + d * DotBombApproach, b0, b1);
                        prior[i][k] += DotBombCost * pen * pen;   // 平方: 稍微靠近幾乎不扣, 真的會撞才重扣
                        if (DebugDots && notes[i].time > 113f && notes[i].time < 115.5f && k < 2) Plugin.Log?.Info($"dot t={notes[i].time:F2} x={notes[i].lineIndex} cand={(k == 0 ? "down" : "up")} pen={pen:F2}");
                    }
                }
            }

            var cost = new float[n][];
            var back = new int[n][];
            cost[0] = prior[0].ToArray();
            back[0] = new int[cand[0].Count];
            for (int i = 1; i < n; i++)
            {
                float g = notes[i].time - notes[i - 1].time;
                cost[i] = new float[cand[i].Count];
                back[i] = new int[cand[i].Count];
                for (int b = 0; b < cand[i].Count; b++)
                {
                    float best = float.MaxValue; int arg = 0;
                    for (int a = 0; a < cand[i - 1].Count; a++)
                    {
                        float c = cost[i - 1][a] + TransitionCost(notes[i - 1], notes[i], cand[i - 1][a], cand[i][b], g);
                        if (c < best) { best = c; arg = a; }
                    }
                    cost[i][b] = best + prior[i][b];
                    back[i][b] = arg;
                }
            }
            var res = new Vector3[n];
            int cur = 0;
            for (int b = 1; b < cand[n - 1].Count; b++) if (cost[n - 1][b] < cost[n - 1][cur]) cur = b;
            for (int i = n - 1; i >= 0; i--)
            {
                res[i] = cand[i][cur];
                cur = back[i][cur];
            }
            return res;
        }

        /// <summary>notes[i] 是不是 "同一時刻好幾顆點塊 (沒有箭頭塊)" 的一員; 是的話 line = 這組的連線方向 (2D, 單位向量, 正負號任意)</summary>
        static bool DotStackLine(List<NoteData> notes, int i, out Vector3 line)
        {
            line = Vector3.zero;
            if (HasDirection(notes[i])) return false;
            int s = i, e = i;
            while (s > 0 && Mathf.Abs(notes[s - 1].time - notes[i].time) < 1e-4f) s--;
            while (e + 1 < notes.Count && Mathf.Abs(notes[e + 1].time - notes[i].time) < 1e-4f) e++;
            if (e == s) return false;
            Vector3 lo = Vector3.zero, hi = Vector3.zero; float best = -1f;
            for (int a = s; a <= e; a++)
            {
                if (HasDirection(notes[a])) return false;
                for (int b = a + 1; b <= e; b++)
                {
                    Vector3 d = BotPlayMath.GetNotePos(notes[b]) - BotPlayMath.GetNotePos(notes[a]); d.z = 0f;
                    if (d.sqrMagnitude > best) { best = d.sqrMagnitude; lo = BotPlayMath.GetNotePos(notes[a]); hi = BotPlayMath.GetNotePos(notes[b]); }
                }
            }
            Vector3 l = hi - lo; l.z = 0f;
            if (l.sqrMagnitude < 0.01f) return false;
            line = l.normalized;
            return true;
        }

        public static float TransitionCost(NoteData prev, NoteData note, Vector3 a, Vector3 b, float g)
        {
            float dt = Vector3.Dot(a, b);
            if (g <= StackGap) return dt >= ChainAlign ? 0f : (g <= ForceChainGap ? 6f : 3f);   // 疊塊/幾乎同時: 當成同一刀
            if (dt <= AlternateDot) return 0f;                                  // 來回揮
            if (g <= ChainGap && dt >= SliderDirAlign && IsSliderTail(prev, note, a, g, b)) return 0f;   // 滑塊
            float reset = ResetScale * Mathf.Exp(-g / ResetTau) + ResetBase;
            // 垂直轉向比完全同向容易一點
            if (dt < ChainAlign) reset *= 0.4f + 0.6f * Mathf.InverseLerp(AlternateDot, ChainAlign, dt);
            return reset;
        }

        // 滑塊判定: note 是不是接在 prev 後面、沿 prev 這一刀的切割方向繼續走的塊.
        //  - 間隔 <= ChainGap
        //  - 兩塊不在同一格, 且 連線方向 和 prevDir 夾角夠小 (斜對角也算: 直箭頭接斜對角約45度, 斜箭頭接斜對角0度)
        //  - tailDir != null(滑塊自己有箭頭)時, 它的方向不能和 prevDir 差太多(反向就是交替, 不是滑塊)
        static bool IsSliderTail(NoteData prev, NoteData note, Vector3 prevDir, float gap, Vector3? tailDir = null)
        {
            if (gap > ChainGap) return false;

            Vector3 delta = BotPlayMath.GetNotePos(note) - BotPlayMath.GetNotePos(prev);
            delta.z = 0f;
            float dist = delta.magnitude;
            if (dist < 0.05f) return false;
            if (Vector3.Dot(prevDir, delta / dist) < SliderAlign) return false;

            if (tailDir.HasValue && Vector3.Dot(prevDir, tailDir.Value) < SliderDirAlign) return false;
            return true;
        }

        static bool HasDirection(NoteData note)
        {
            return note.cutDirection != NoteCutDirection.Any && note.cutDirection != NoteCutDirection.None;
        }

        // 角度: 0=上, 90=右, 180=下, 270=左 (和 BotPlayMath.GetCutAngle 一致)
        static Vector3 CutDir(NoteData note)
        {
            float a = BotPlayMath.GetCutAngle(note) * Mathf.Deg2Rad;
            return new Vector3(Mathf.Sin(a), Mathf.Cos(a), 0f).normalized;
        }
    }

    /// <summary>
    /// 躲炸彈: 在 NoteSwingPlanner 生成好關鍵幀軌道之後做後處理.
    /// 1) 危險時間窗由幾何推出: 炸彈飛進"劍夠得著的 z 範圍"到"飛過手"之間 (注意在 note.time 之後!)
    /// 2) 目標點 = 視窗內所有炸彈 "斜對角點(以當前瞄準點為中心點對稱)" 的平均 (同一層的炸彈先合併)
    /// 3) 在候選點裡挑 "按真實時間軌跡檢測確實躲得開" 且離目標最近的點, 把劍混合過去
    /// 命中幀(tag==1)永遠不動, 所以切方塊的精度不受影響.
    /// </summary>
    public static class BombAvoider
    {
        // ================= 可調引數 =================
        public const float BombRadius = 0.20f;   // 炸彈半徑 0.18 + 劍身半徑 0.02
        // 在判定半徑之外再留的餘量(米). 原本 0.07: 劍總是貼著炸彈過 (斯皮奇 Hard: 生成中位 0.54 m, 真人 0.90 m).
        // 真人 40 份回放 / 5719 顆炸彈: 距離中位 1.00 m, P10 0.66 m, < 0.40 m 只有 3%
        // 2026-12-14 改成 0.05: 炸彈實際碰撞範圍很小 (真人回放: 撞到的劍身離炸彈中心 6~10 cm, 5~15 cm 擦過沒撞到的很多),
        // 0.30 會讓炸彈旁邊那格的方塊預揮 / 收勢被推開 (Armageddon Hard 炸彈 0.3 s 內: 預揮不足 27%, 真人 3%)
        public static float Safety = 0.05f;
        // 點塊選方向時用大的餘量: 選方向不會把揮刀推歪, 能從離炸彈遠的那一側揮就從那一側 (真人: 和炸彈反方向揮).
        // 這裡只看預揮 / 收勢路上的一個點, 實際的弧線更大, 0.30 時 Armageddon E 57.4 s 劍尖從炸彈旁 12 cm 劃過
        public static float DotBombSafety = 0.60f;
        public static bool PreferUp = true;      // 躲避時優先把劍舉起朝上 (真人 55~58%)
        // 模型有炸彈習慣時: 餘量按 "這個模型 / 作者參考值" 的 P10 距離差調整, 劍在上方的比例 >= 45% 才優先舉劍
        const float RefBombClearP10 = 0.69f;
        static Core.BombStyle BombStyleNow => ModelManager.Current?.style?.bombs;
        public static bool SafetyFromModel = false;   // 舊版: 按模型的炸彈距離 P10 調餘量 (那是結果不是餘量, 停用)
        public static float SafetyNow => SafetyFromModel && BombStyleNow != null ? Mathf.Clamp(Safety + (BombStyleNow.clearP10 - RefBombClearP10), 0.15f, 0.60f) : Safety;
        public static bool PreferUpNow => BombStyleNow != null ? BombStyleNow.upShare >= 0.45f : PreferUp;
        public static float UpMargin = 0.30f;    // 朝上時額外要求的餘量 (最後的手臂動作會讓手移動, 規劃時的檢查不夠保守)
        public const float SaberStart = 0.30f;   // 劍身起點(離手腕)
        public const float SaberLen = 1.60f;     // 手腕(旋轉中心) -> 劍尖. 真人 replay 實測: 命中時方塊中心到控制器的距離 p99=1.57m, 再減去 pommel 0.20, 取 1.6 偏保守
        public const float BombHitZ = 0.72f;     // 炸彈在 note.time 時的真實 z (真人 replay 迴歸: z0=0.722). 注意不是 CutDistanceZ=1.5!
        public static float BombSpeed = 19.25f; // 炸彈飛向玩家的速度(米/歌曲秒). 真人 replay 迴歸=19.25; 換圖請改成該圖 NJS
        public const float Ramp = 0.04f;         // 偏移淡入淡出的時長
        public const float LockRamp = 0.03f;     // 離命中幀多近開始把偏移收回 0
        public const float DenseStep = 1f / 60f; // 視窗內加密關鍵幀的間隔
        public const float EvalDt = 1f / 120f;   // 檢測取樣間隔
        public const float BombLayerGap = 0.02f; // 炸彈時間間隔 <= 此值算同一"層"(風格同 DotChainGap/ForceChainGap)
        public const float GridCenterX = 0f;      // 12 格(4列x3行)的中心: 6和7之間
        public static float GridCenterY => 1.25f + BotPlayMath.NoteYOffset;   // 中間一行的高度
        public static float ClusterGap = 0.5f;    // 相鄰炸彈間隔 <= 此值(且中間沒命中幀)算同一串, 整串期間劍保持躲避姿勢
        public static float MaxClusterSpan = 0.6f;// 一串炸彈最長跨度, 超過就拆開 (原本 1.5: 整串一個姿勢, 繞圈炸彈時劍僵住指著中間的洞; 真人會跟著炸彈順序換姿勢)
        public const float FadeOut = 0.12f;      // 炸彈過去後, 劍從躲避姿勢淡回原軌跡的時長
        public const float MaxDodgeSpeed = 1800f; // 躲避入場/出場的平均角速度上限(度/秒); 平滑曲線峰值約 1.5 倍, 和揮刀的 MaxAvgSpeed 同量級
        public const float PreHold = 0.10f;      // 下一刀命中前這麼久開始預揮, 淡出必須在這之前完成

        // 危險窗 = [bomb.t - Before, bomb.t + After]; Before 可以為負(視窗從 note.time 之後才開始). 由 Configure 算出
        static float Before = 0f;
        static float After = 0.08f;

        struct Bomb { public float t; public Vector3 p; }

        /// <summary>炸彈在 note.time 時 z=BombHitZ, 之後繼續往玩家飛.
        /// 中心 z &lt; 手腕z+劍長+半徑 時劍尖夠得著; z &lt; 手腕z-半徑 時已經飛過手.</summary>
        static bool s_isLeft;

        static void Configure(Vector3 wrist, bool isLeft)
        {
            s_isLeft = isLeft;
            float reachZ = wrist.z + HumanModel.MaxWristForwardZ + SaberLen + BombRadius;
            float behindZ = wrist.z - BombRadius;
            Before = (reachZ - BombHitZ) / BombSpeed;
            After = (BombHitZ - behindZ) / BombSpeed;
        }

        /// <returns>本輪發現的碰撞數(0 說明已經全部躲開)</returns>
        public static int Apply(List<PoseKey> track, List<NoteData> notes, List<NoteData> bombs, Vector3 wrist, bool isLeft)
        {
            if (bombs == null || bombs.Count == 0 || track.Count < 2) return 0;
            Configure(wrist, isLeft);

            var bl = new List<Bomb>(bombs.Count);
            foreach (var b in bombs) bl.Add(new Bomb { t = b.time, p = BotPlayMath.GetNotePos(b) });
            bl.Sort((x, y) => x.t.CompareTo(y.t));
            Bomb[] B = bl.ToArray();
            List<Vector3> cands = BuildCandidates(notes, bombs);

            // 炸彈可能出現在這隻手第一個音符之前 / 最後一個音符之後: 軌道兩端各補一個停靠關鍵幀,
            // 這樣那些炸彈也有幀可以調整 (否則會被 "tb 超出軌道範圍" 直接跳過)
            float padFirst = B[0].t - 1.0f, padLast = B[B.Length - 1].t + 1.0f;
            if (padFirst < track[0].t) track.Insert(0, new PoseKey(padFirst, track[0].q));
            if (padLast > track[track.Count - 1].t) track.Add(new PoseKey(padLast, track[track.Count - 1].q));

            // 命中幀時刻(從不被修改): 用來把炸彈分段, 以及判斷下一刀什麼時候開始預揮
            var allLocks = new List<float>();
            for (int k = 0; k < track.Count; k++) if (track[k].tag == 1) allLocks.Add(track[k].t);

            int collisions = 0;
            int bi = 0;
            while (bi < B.Length)
            {
                // 0) 分組: 相鄰炸彈間隔 <= ClusterGap, 中間沒有命中幀, 總跨度 <= MaxClusterSpan 的算同一串.
                //    整串炸彈只做一次躲避, 劍在整串期間保持同一個姿勢(不會炸彈一顆顆來就上下抖).
                int bj = bi;
                while (bj + 1 < B.Length
                       && B[bj + 1].t - B[bj].t <= ClusterGap
                       && B[bj + 1].t - B[bi].t <= MaxClusterSpan
                       && !LockBetween(allLocks, B[bj].t, B[bj + 1].t))
                    bj++;

                float tb = B[bi].t, tF = tb - Before, tL = B[bj].t + After;
                int next = bj + 1;
                if (tb < track[0].t - Before || B[bj].t > track[track.Count - 1].t + After
                    || Clearance(track, B, wrist, tF, tL) >= SafetyNow)
                {
                    bi = next; continue;
                }
                collisions++;

                // 0.5) 先試最小偏移: 原本的揮刀軌跡照走, 只把會碰到炸彈的那幾幀往遠離炸彈的方向轉剛好夠的角度.
                //      躲得開就用這個; 不然才換成整串期間停在躲避姿勢 (會一直停到下一刀前, 命中幀變成瞬間甩過去, 節奏全亂: Armageddon E+ 0:07)
                int nextHit = LowerBoundFloat(allLocks, tb);
                bool Near(List<float> hits, int i) => hits.Count > 0 && i >= 0 && i < allLocks.Count && hits.Exists(h => Mathf.Abs(h - allLocks[i]) < 0.002f);
                bool hard = Near(HardHits, nextHit), gentle = !hard && (Near(SafeHits, nextHit) || Near(SafeHits, nextHit - 1));
                if (Deflect && !hard && TryDeflect(track, B, wrist, tF, tL, gentle ? SafeClear : SafetyNow, out var dSeg, out int dI0, out int dI1))
                {
                    track.RemoveRange(dI0, dI1 - dI0 + 1);
                    track.InsertRange(dI0, dSeg);
                    bi = next; continue;
                }

                // 1) 目標點: 整串炸彈的"斜對角點"平均; 再挑一個真正躲得開、離目標最近的點
                Vector3 aim = B[bi].p;
                Vector3 f = Sample(track, tb) * Vector3.forward;
                if (f.z > 0.05f) aim = wrist + f * ((B[bi].p.z - wrist.z) / f.z);
                Vector3 target = OppositeTarget(B, tF, tL);
                Vector3 safe = PickSafePoint(cands, B, wrist, tF, tL, aim, target);
                Vector3 safeDir = HumanModel.AimAt(s_isLeft, safe) * Vector3.forward;

                // 躲避姿勢: 只改"劍指向", 滾轉(繞劍身)沿用入場時原軌跡的姿勢 -> 不會憑空多轉半圈/一圈
                Quaternion qIn = Sample(track, tF - Ramp);
                Quaternion qSafe = AimRotation(qIn * Vector3.forward, safeDir) * qIn;

                // 2) 放手時機: 這串炸彈過去之後繼續保持, 直到下一刀預揮開始之前(PreHold)才淡出.
                //    (下一刀通常是向下切, 預揮本來就從上面開始, 所以手不用先放下來)
                //    淡出時長按角度限速: 角度越大越慢, 人手轉不了那麼快
                int li = LowerBoundFloat(allLocks, tL);
                float fadeOut = Mathf.Max(FadeOut, Quaternion.Angle(Sample(track, tL + 0.12f), qSafe) / MaxDodgeSpeed);
                float tOut = tL;
                if (li < allLocks.Count)
                {
                    float nl = allLocks[li];
                    tOut = Mathf.Max(tL, nl - PreHold - fadeOut);
                    fadeOut = Mathf.Clamp(nl - PreHold - tOut, Ramp, fadeOut);
                }

                // 3) 入場時長同樣按角度限速. 前一刀離得太近來不及時, 依次試 1.0 / 0.7 / 0.5 倍時長, 取第一個躲得開的
                float fadeIn = Mathf.Max(Ramp, Quaternion.Angle(qIn, qSafe) / MaxDodgeSpeed);
                List<PoseKey> bestSeg = null; int bestI0 = 0, bestI1 = 0; float bestC = -9f;
                float[] scales = { 1f, 0.7f, 0.5f };
                for (int sc = 0; sc < scales.Length; sc++)
                {
                    float fi = Mathf.Max(Ramp, fadeIn * scales[sc]);
                    float S0 = tF - fi - 0.01f, S1 = tOut + fadeOut + 0.01f;
                    int i0 = Mathf.Max(0, LowerBound(track, S0) - 1);
                    int i1 = Mathf.Min(track.Count - 1, LowerBound(track, S1));

                    // 視窗內加密關鍵幀(軌跡形狀不變), 這樣才有地方做偏移
                    List<PoseKey> sub = Densify(track, i0, i1, S0, S1);
                    var locks = new List<float>();
                    for (int k = 0; k < sub.Count; k++) if (sub[k].tag == 1) locks.Add(sub[k].t);

                    // 命中幀不動, 其餘幀按權重過渡到 qSafe. 過渡用 AimSlerp: 劍尖沿最短大圓弧走, 不會繞到身後
                    for (int k = 0; k < sub.Count; k++)
                    {
                        PoseKey key = sub[k];
                        if (key.tag == 1) continue;
                        float w = Weight(key.t, tF, fi, tOut, fadeOut, locks);
                        if (w > 0f) { key.q = AimSlerp(key.q, qSafe, w); sub[k] = key; }
                    }

                    var tt = new List<PoseKey>(track.Count + sub.Count);
                    for (int k = 0; k < i0; k++) tt.Add(track[k]);
                    tt.AddRange(sub);
                    for (int k = i1 + 1; k < track.Count; k++) tt.Add(track[k]);
                    float c = Clearance(tt, B, wrist, S0 + 0.01f, S1 - 0.01f);
                    if (bestSeg == null || c > bestC) { bestC = c; bestSeg = sub; bestI0 = i0; bestI1 = i1; }
                    if (c >= SafetyNow) break;
                }
                track.RemoveRange(bestI0, bestI1 - bestI0 + 1);
                track.InsertRange(bestI0, bestSeg);
                bi = next;
            }
            return collisions;
        }

        // 重新規劃時 (NoteSwingPlanner.SafeNotes / SafeNotesHard) 的命中時刻. 兩刀很近時躲避姿勢會讓劍停在頭頂, 下一刀從反方向切下去, 所以
        // 第一次重做: 這幾刀旁邊的炸彈盡量用最小偏移, 不會真的碰到 (SafeClear) 就好; 還是不行才反過來, 一定用躲避姿勢
        public static readonly List<float> SafeHits = new List<float>(), HardHits = new List<float>();
        const float SafeClear = -0.01f;             // 相對 BombRadius (0.20); 遊戲實際的碰撞半徑是 0.18
        public static bool Deflect = true;          // debug: false = 一律用躲避姿勢 (舊版)
        public static float MaxDeflect = 70f;       // 最小偏移最多轉幾度, 再多就改用躲避姿勢
        public static float DeflectSmooth = 0.04f;  // 偏移量的時間平滑 (秒)
        const float DeflectStep = 3f;

        /// <summary>
        /// 最小偏移: 視窗內每一幀 (命中幀除外) 找出需要轉多少才離炸彈夠遠, 轉軸 = 讓劍身最近點遠離炸彈的方向.
        /// 偏移量先往前後各延伸一點再平滑 (平滑會把峰值削低), 靠近命中幀時收回 0. 躲得開 (Clearance &gt;= SafetyNow) 才回傳 true
        /// </summary>
        static bool TryDeflect(List<PoseKey> track, Bomb[] B, Vector3 wrist, float tF, float tL, float accept, out List<PoseKey> seg, out int i0, out int i1)
        {
            float S0 = tF - 0.15f, S1 = tL + 0.15f;
            i0 = Mathf.Max(0, LowerBound(track, S0) - 1);
            i1 = Mathf.Min(track.Count - 1, LowerBound(track, S1));
            seg = Densify(track, i0, i1, S0, S1);
            float need = SafetyNow + 0.03f;
            int n = seg.Count;
            var rot = new Vector3[n];   // 每一幀的偏移 (軸 * 角度, 度)
            var locks = new List<float>();
            for (int k = 0; k < n; k++) if (seg[k].tag == 1) locks.Add(seg[k].t);
            int lo = LowerBoundBomb(B, S0 - After), hi = LowerBoundBomb(B, S1 + Before);
            for (int k = 0; k < n; k++)
            {
                if (seg[k].tag == 1) continue;
                float t = seg[k].t;
                Quaternion q = seg[k].q;
                Vector3 total = Vector3.zero;
                for (int it = 0; it * DeflectStep < MaxDeflect; it++)
                {
                    float worst = 9f; Vector3 wc = Vector3.zero;
                    var saber = new SaberLine(q);
                    for (int i = lo; i < hi; i++)
                    {
                        if (t < B[i].t - Before || t > B[i].t + After) continue;
                        Vector3 c = B[i].p; c.z = BombHitZ + (B[i].t - t) * BombSpeed;
                        float d = saber.Dist(c) - BombRadius;
                        if (d < worst) { worst = d; wc = c; }
                    }
                    if (worst >= need) break;
                    // 劍身上離炸彈最近的點 -> 往遠離炸彈的方向轉
                    Vector3 f = q * Vector3.forward;
                    Vector3 a = HumanModel.WristForDir(s_isLeft, f);
                    Vector3 away = (a + f * Mathf.Max(SaberStart, Vector3.Dot(wc - a, f))) - wc;
                    away -= f * Vector3.Dot(away, f);
                    if (away.sqrMagnitude < 1e-8f) away = Vector3.Cross(f, Vector3.forward);
                    Vector3 ax = Vector3.Cross(f, away.normalized);
                    if (ax.sqrMagnitude < 1e-8f) break;
                    ax.Normalize();
                    q = Quaternion.AngleAxis(DeflectStep, ax) * q;
                    total += ax * DeflectStep;
                }
                rot[k] = total;
            }
            // 延伸 + 平滑 (按時間), 命中幀附近收回
            var ext = new Vector3[n];
            for (int k = 0; k < n; k++)
            {
                Vector3 bestV = rot[k];
                for (int j = 0; j < n; j++)
                    if (Mathf.Abs(seg[j].t - seg[k].t) <= DeflectSmooth && rot[j].sqrMagnitude > bestV.sqrMagnitude) bestV = rot[j];
                ext[k] = bestV;
            }
            bool anyRot = false;
            var outSeg = new List<PoseKey>(seg);
            for (int k = 0; k < n; k++)
            {
                if (seg[k].tag == 1) continue;
                Vector3 acc = Vector3.zero; float ws = 0f;
                for (int j = 0; j < n; j++)
                {
                    float dt = seg[j].t - seg[k].t;
                    if (Mathf.Abs(dt) > 3f * DeflectSmooth) continue;
                    float w = Mathf.Exp(-0.5f * dt * dt / (DeflectSmooth * DeflectSmooth));
                    acc += ext[j] * w; ws += w;
                }
                Vector3 v = ws > 0f ? acc / ws : Vector3.zero;
                float dl = 9f;
                foreach (float l in locks) dl = Mathf.Min(dl, Mathf.Abs(seg[k].t - l));
                v *= Smooth(dl / LockRamp);
                float ang = v.magnitude;
                if (ang < 0.01f) continue;
                anyRot = true;
                var key = outSeg[k];
                key.q = Quaternion.AngleAxis(ang, v / ang) * key.q;
                outSeg[k] = key;
            }
            if (!anyRot) return false;
            var tt = new List<PoseKey>(track.Count + n);
            for (int k = 0; k < i0; k++) tt.Add(track[k]);
            tt.AddRange(outSeg);
            for (int k = i1 + 1; k < track.Count; k++) tt.Add(track[k]);
            if (Clearance(tt, B, wrist, tF, tL) < accept) return false;
            seg = outSeg;
            return true;
        }

        // 劍尖沿最短大圓弧從 a 的指向轉到 b 的指向 (Quaternion.Slerp 在兩個姿勢差很大時, 指向會繞到身後/轉一圈);
        // 繞劍身的滾轉角單獨、線性地過渡
        public static Quaternion AimSlerp(Quaternion a, Quaternion b, float u)
        {
            if (u <= 0f) return a;
            if (u >= 1f) return b;
            Vector3 fa = a * Vector3.forward, fb = b * Vector3.forward;
            // 兩個指向接近相反時, 最短大圓弧的平面不穩定 (每個關鍵幀的 fa 稍微不同, 弧就在背後 / 前面之間翻來翻去,
            // 劍會在一幀內翻 150°). 這時固定經過前方的控制點 c 繞過去 (和揮刀之間的 SlerpVia 一樣)
            if ((NoteSwingPlanner.Legacy & 2) == 0 && NoteSwingPlanner.ViaControl(fa.normalized, fb.normalized, Vector3.forward, out Vector3 c))
            {
                Quaternion qEndV = Quaternion.FromToRotation(c, fb) * Quaternion.FromToRotation(fa, c) * a;
                float angV = TwistAngle(b, qEndV, fb);
                Vector3 fuV = NoteSwingPlanner.SlerpVia(fa, fb, u, Vector3.forward);
                Vector3 mid = Vector3.Slerp(fa, c, u);   // 分兩段搬運滾轉 (經過 fa->c 弧上的點, 不會遇到正反向的奇異點)
                Quaternion qdV = Quaternion.FromToRotation(mid, fuV) * Quaternion.FromToRotation(fa, mid) * a;
                return Quaternion.AngleAxis(angV * u, fuV) * qdV;
            }
            Quaternion rot = AimRotation(fa, fb);
            Quaternion qEnd = rot * a;                          // 指向 = fb, 滾轉 = 平行搬運
            float ang = TwistAngle(b, qEnd, fb);
            Quaternion qd = Quaternion.Slerp(Quaternion.identity, rot, u) * a;
            Vector3 fu = qd * Vector3.forward;
            return Quaternion.AngleAxis(ang * u, fu) * qd;
        }

        // b 相對 qEnd (兩者指向相同 = fb) 還差多少滾轉 (度, 繞 fb)
        static float TwistAngle(Quaternion b, Quaternion qEnd, Vector3 fb)
        {
            Quaternion tw = b * Quaternion.Inverse(qEnd);
            if (tw.w < 0f) tw = new Quaternion(-tw.x, -tw.y, -tw.z, -tw.w);
            float ang; Vector3 axis;
            tw.ToAngleAxis(out ang, out axis);
            if (ang > 180f) ang -= 360f;
            if (Vector3.Dot(axis, fb) < 0f) ang = -ang;
            return ang;
        }

        // fa -> fb 的最短旋轉; 幾乎正反向時固定從"朝前"那一側繞過去
        static Quaternion AimRotation(Vector3 fa, Vector3 fb)
        {
            if (Vector3.Dot(fa, fb) < -0.995f)
            {
                Vector3 ax = Vector3.Cross(fa, Vector3.forward);
                if (ax.sqrMagnitude < 1e-6f) ax = Vector3.right;
                return Quaternion.AngleAxis(180f, ax.normalized);
            }
            return Quaternion.FromToRotation(fa, fb);
        }

        static bool LockBetween(List<float> locks, float a, float b)
        {
            int i = LowerBoundFloat(locks, a + 1e-5f);
            return i < locks.Count && locks[i] < b;
        }

        static int LowerBoundFloat(List<float> v, float t)
        {
            int lo = 0, hi = v.Count;
            while (lo < hi) { int mid = (lo + hi) >> 1; if (v[mid] < t) lo = mid + 1; else hi = mid; }
            return lo;
        }

        /// <summary>躲避完成後的自檢: hit=仍會撞到的炸彈數, near=離炸彈小於安全餘量的數. 每個仍會撞的炸彈會單獨打一行日誌</summary>
        public static void CountRemaining(List<PoseKey> track, List<NoteData> bombs, Vector3 wrist, bool isLeft, out int hit, out int near)
        {
            hit = 0; near = 0;
            Configure(wrist, isLeft);
            var bl = new List<Bomb>(bombs.Count);
            foreach (var b in bombs) bl.Add(new Bomb { t = b.time, p = BotPlayMath.GetNotePos(b) });
            bl.Sort((x, y) => x.t.CompareTo(y.t));
            Bomb[] B = bl.ToArray();
            int logged = 0;
            for (int i = 0; i < B.Length; i++)
            {
                float c = Clearance(track, B, wrist, B[i].t - Before, B[i].t + After);
                if (c < 0f)
                {
                    hit++;
                    if (logged++ < 40) LogRemaining(track, B, i, wrist, c);
                }
                else if (c < SafetyNow) near++;
            }
        }

        static void LogRemaining(List<PoseKey> track, Bomb[] B, int i, Vector3 wrist, float clr)
        {
            // 格子編號 1..12 (左上=1, 右下=12)
            int col = Mathf.Clamp(Mathf.RoundToInt(B[i].p.x / 0.6f + 1.5f), 0, 3);
            int row = Mathf.Clamp(Mathf.RoundToInt((B[i].p.y - 0.72f - BotPlayMath.NoteYOffset) / 0.53f), 0, 2);
            int cell = (2 - row) * 4 + col + 1;

            // 這顆炸彈自己的視窗裡, 最近的時刻 / 距離最近命中幀(tag==1)多遠 / 是否在軌道範圍外
            float bestD = 9f, bestT = B[i].t;
            for (float t = B[i].t - Before; t <= B[i].t + After; t += EvalDt)
            {
                Vector3 c = B[i].p;
                c.z = BombHitZ + (B[i].t - t) * BombSpeed;
                float d = new SaberLine(Sample(track, t)).Dist(c) - BombRadius;
                if (d < bestD) { bestD = d; bestT = t; }
            }
            float nearestHit = 9f;
            for (int k = 0; k < track.Count; k++)
                if (track[k].tag == 1) nearestHit = Mathf.Min(nearestHit, Mathf.Abs(track[k].t - bestT));
            bool outside = B[i].t < track[0].t || B[i].t > track[track.Count - 1].t;

            // 同一時刻附近的炸彈(格子編號), 方便看是不是整排炸彈
            var near = new System.Text.StringBuilder();
            for (int j = 0; j < B.Length; j++)
            {
                if (Mathf.Abs(B[j].t - B[i].t) > 0.1f) continue;
                int cc = Mathf.Clamp(Mathf.RoundToInt(B[j].p.x / 0.6f + 1.5f), 0, 3);
                int rr = Mathf.Clamp(Mathf.RoundToInt((B[j].p.y - 0.72f - BotPlayMath.NoteYOffset) / 0.53f), 0, 2);
                near.Append((2 - rr) * 4 + cc + 1).Append(' ');
            }
            Plugin.Log?.Info(string.Format(
                "[BombAvoider v6] 仍会撞: 炸弹t={0:F3} 格={1} 间隙={2:F3} 最近时刻=t{3:+0.000;-0.000} 距命中帧={4:F3}s 轨道外={5} 同时炸弹格=[{6}]",
                B[i].t, cell, clr, bestT - B[i].t, nearestHit, outside, near.ToString().Trim()));
        }

        // ---------- 偏移權重: 視窗內=1, 兩側淡出; 靠近命中幀時收回到 0 ----------
        // 躲避強度: tIn 之前用 fadeIn 淡入, [tIn,tOut] 為 1, tOut 之後用 fadeOut 淡出; 靠近命中幀時收回到 0
        static float Weight(float t, float tIn, float fadeIn, float tOut, float fadeOut, List<float> locks)
        {
            float w = 1f;
            if (t < tIn) w = Smooth(1f - (tIn - t) / fadeIn);
            else if (t > tOut) w = Smooth(1f - (t - tOut) / fadeOut);
            float dl = 9f;
            for (int i = 0; i < locks.Count; i++) dl = Mathf.Min(dl, Mathf.Abs(t - locks[i]));
            return w * Smooth(dl / LockRamp);
        }

        static float Smooth(float u) { u = Mathf.Clamp01(u); return u * u * (3f - 2f * u); }

        // ---------- 斜對角平均 ----------
        // 格子編號:  1  2  3  4
        //            5  6  7  8
        //            9 10 11 12
        // 每顆炸彈的"斜對角" = 以格子中心(6和7之間)點對稱的格子: 12->1, 9->4, 10->3, 11->2 ...
        // 例: 只有12有炸彈 -> 劍指向1;  9/10/11/12 都有炸彈 -> 對角是 4/3/2/1, 平均 = 2和3之間(上排正中).
        // 時間間隔 <= BombLayerGap 的炸彈算同一層, 層內先平均, 再對各層平均.
        static Vector3 OppositeTarget(Bomb[] B, float t0, float t1)
        {
            int lo = LowerBoundBomb(B, t0 - After), hi = LowerBoundBomb(B, t1 + Before);
            float sx = 0f, sy = 0f; int layers = 0;
            int i = lo;
            while (i < hi)
            {
                float tl = B[i].t;
                float lx = 0f, ly = 0f; int cnt = 0;
                while (i < hi && B[i].t - tl <= BombLayerGap)
                {
                    lx += 2f * GridCenterX - B[i].p.x;
                    ly += 2f * GridCenterY - B[i].p.y;
                    cnt++; i++;
                }
                if (cnt > 0) { sx += lx / cnt; sy += ly / cnt; layers++; }
            }
            if (layers == 0) return new Vector3(GridCenterX, GridCenterY, BotPlayMath.CutDistanceZ);
            return new Vector3(sx / layers, sy / layers, BotPlayMath.CutDistanceZ);
        }

        // ---------- 選點: 候選點裡 "真的躲得開(按炸彈飛行軌跡檢測)" 的, 離目標最近 ----------
        static Vector3 PickSafePoint(List<Vector3> cands, Bomb[] B, Vector3 wrist, float t0, float t1, Vector3 aim, Vector3 target)
        {
            // 0) 真人的習慣: 炸彈飛過來、手上沒有方塊要切時, 劍多半直接舉起朝上 (55~58%, 朝下 15~17%, 往前約 20%;
            //    40 份回放 / 2700 次統計). 朝上躲得開就朝上 (劍尖稍微往前, 不會戳到頭)
            if (PreferUpNow)
            {
                Vector3 up = wrist + new Vector3(0f, 2.0f, 0.6f);
                if (ClearanceConst(HumanModel.AimAt(s_isLeft, up), B, wrist, t0, t1) >= SafetyNow + UpMargin) return up;
            }

            // 1) 斜對角目標本身能躲開 -> 直接朝它
            Quaternion qt = HumanModel.AimAt(s_isLeft, target);
            if (ClearanceConst(qt, B, wrist, t0, t1) >= SafetyNow + 0.02f) return target;

            // 2) 否則在候選點裡, 取"能躲開"且離目標最近的; 都躲不開就取最安全的
            Vector3 best = target, fallback = target;
            float bestCost = float.MaxValue, fallbackClear = -9f;
            for (int g = 0; g < cands.Count; g++)
            {
                Vector3 p = cands[g];
                Quaternion q = HumanModel.AimAt(s_isLeft, p);
                float c = ClearanceConst(q, B, wrist, t0, t1);
                if (c > fallbackClear) { fallbackClear = c; fallback = p; }
                if (c >= SafetyNow + 0.02f)
                {
                    float cost = Dist2D(p, target) + 0.02f * Dist2D(p, aim);
                    if (cost < bestCost) { bestCost = cost; best = p; }
                }
            }
            return bestCost < float.MaxValue ? best : fallback;
        }

        // 劍保持固定朝向 q 時, 視窗內離炸彈的最小間隙
        static List<NoteData> _poseCacheSrc;
        static Bomb[] _poseCache;

        /// <summary>
        /// 劍固定指向 aimPoint 時, [t0, t1] 內離炸彈多近: 0 = 夠遠 (>= Safety), 1 = 碰到, 中間線性.
        /// 點塊方向規劃用 (預揮 / 收勢的路上有沒有炸彈)
        /// </summary>
        public static float PoseBombCost(List<NoteData> bombs, Vector3 wrist, bool isLeft, Vector3 aimPoint, float t0, float t1)
        {
            if (bombs == null || bombs.Count == 0) return 0f;
            if (!ReferenceEquals(_poseCacheSrc, bombs))
            {
                var bl = new List<Bomb>(bombs.Count);
                foreach (var b in bombs) bl.Add(new Bomb { t = b.time, p = BotPlayMath.GetNotePos(b) });
                bl.Sort((x, y) => x.t.CompareTo(y.t));
                _poseCache = bl.ToArray(); _poseCacheSrc = bombs;
            }
            Configure(wrist, isLeft);
            float c = ClearanceConst(HumanModel.AimAt(isLeft, aimPoint), _poseCache, wrist, t0, t1);
            float sf = Mathf.Max(SafetyNow, DotBombSafety);
            return c >= sf ? 0f : Mathf.Clamp01(1f - c / sf);
        }

        static float ClearanceConst(Quaternion q, Bomb[] B, Vector3 wrist, float t0, float t1)
        {
            int lo = LowerBoundBomb(B, t0 - After), hi = LowerBoundBomb(B, t1 + Before);
            float best = 9f;
            var saber = new SaberLine(q);
            for (int i = lo; i < hi; i++)
            {
                float a = Mathf.Max(t0, B[i].t - Before), e = Mathf.Min(t1, B[i].t + After);
                for (float t = a; t <= e + 1e-5f; t += EvalDt)
                {
                    Vector3 c = B[i].p;
                    c.z = BombHitZ + (B[i].t - t) * BombSpeed;
                    float d = saber.Dist(c) - BombRadius;
                    if (d < best) best = d;
                }
            }
            return best;
        }

        // 候選點 = 譜面裡出現過的位置及中點 + 一圈均勻點陣(允許劍躲到格子外面一點)
        static List<Vector3> BuildCandidates(List<NoteData> notes, List<NoteData> bombs)
        {
            List<Vector3> all = BuildGrid(notes, bombs);
            for (float x = -1.05f; x <= 1.051f; x += 0.15f)
                for (float y = 0.55f; y <= 1.951f; y += 0.15f)
                    AddUnique(all, new Vector3(x, y, BotPlayMath.CutDistanceZ));
            return all;
        }


        // 網格點直接取自譜面裡實際出現過的方塊/炸彈位置(保證和 GetNotePos 同一座標系), 再補相鄰點中點
        static List<Vector3> BuildGrid(List<NoteData> notes, List<NoteData> bombs)
        {
            var basePts = new List<Vector3>();
            if (notes != null) foreach (var n in notes) AddUnique(basePts, BotPlayMath.GetNotePos(n));
            foreach (var b in bombs) AddUnique(basePts, BotPlayMath.GetNotePos(b));
            var all = new List<Vector3>(basePts);
            for (int i = 0; i < basePts.Count; i++)
                for (int j = i + 1; j < basePts.Count; j++)
                    if (Dist2D(basePts[i], basePts[j]) <= 0.7f)
                        AddUnique(all, (basePts[i] + basePts[j]) * 0.5f);
            return all;
        }

        static void AddUnique(List<Vector3> list, Vector3 p)
        {
            for (int i = 0; i < list.Count; i++) if (Dist2D(list[i], p) < 0.05f) return;
            list.Add(p);
        }

        static float Dist2D(Vector3 a, Vector3 b)
        {
            float dx = a.x - b.x, dy = a.y - b.y;
            return Mathf.Sqrt(dx * dx + dy * dy);
        }

        // ---------- 碰撞檢測: 返回 (最近距離 - 炸彈半徑), 越大越安全 ----------
        static float Clearance(List<PoseKey> keys, Bomb[] B, Vector3 wrist, float t0, float t1)
        {
            int lo = LowerBoundBomb(B, t0 - After), hi = LowerBoundBomb(B, t1 + Before);
            float best = 9f;
            var sabers = new List<SaberLine>();   // 同一時刻的炸彈 (整排) 取樣時間都一樣, 劍的位置只算一次
            for (int i = lo; i < hi; i++)
            {
                float a = Mathf.Max(t0, B[i].t - Before), e = Mathf.Min(t1, B[i].t + After);
                if (i == lo || B[i].t != B[i - 1].t)
                {
                    sabers.Clear();
                    for (float t = a; t <= e + 1e-5f; t += EvalDt) sabers.Add(new SaberLine(Sample(keys, t)));
                }
                int k = 0;
                for (float t = a; t <= e + 1e-5f; t += EvalDt)
                {
                    Vector3 c = B[i].p;
                    c.z = BombHitZ + (B[i].t - t) * BombSpeed;   // note.time 時在 BombHitZ, 之前更遠, 之後更近
                    float d = sabers[k++].Dist(c) - BombRadius;
                    if (d < best) best = d;
                }
            }
            return best;
        }

        // 劍朝向 q 時的劍身線段. 手腕位置隨劍的指向移動 (和 PoseCalculator 用同一個手臂模型), 只看指向,
        // 所以同一個朝向要和很多顆炸彈 / 很多個時間比時只算一次 (炸彈幾千顆的譜, 每顆都重算會占掉九成以上的生成時間)
        readonly struct SaberLine
        {
            readonly Vector3 a, ab; readonly float len2;
            public SaberLine(Quaternion q)
            {
                // 和最終輸出用同一套人體模型: 先限位, 再由指向算手腕位置
                Vector3 f = HumanModel.LimitForward(s_isLeft, q * Vector3.forward);
                a = HumanModel.WristForDir(s_isLeft, f) + f * SaberStart;
                ab = f * (SaberLen - SaberStart);
                len2 = ab.sqrMagnitude;
            }
            /// <summary>劍身離 c 最近多少 (米)</summary>
            public float Dist(Vector3 c)
            {
                float s = Mathf.Clamp01(Vector3.Dot(c - a, ab) / len2);
                return (c - (a + ab * s)).magnitude;
            }
        }

        // ---------- 軌道工具 ----------
        static List<PoseKey> Densify(List<PoseKey> tr, int i0, int i1, float S0, float S1)
        {
            var res = new List<PoseKey>(i1 - i0 + 1 + 32);
            res.Add(tr[i0]);
            for (int i = i0 + 1; i <= i1; i++)
            {
                PoseKey a = res[res.Count - 1], k = tr[i];
                float gap = k.t - a.t;
                if (gap > DenseStep * 1.5f && k.t > S0 && a.t < S1)
                {
                    int nn = Mathf.CeilToInt(gap / DenseStep);
                    for (int j = 1; j < nn; j++)
                    {
                        float u = j / (float)nn;
                        res.Add(new PoseKey(a.t + gap * u, Quaternion.Slerp(a.q, k.q, u)));
                    }
                }
                res.Add(k);
            }
            return res;
        }

        static Quaternion Sample(List<PoseKey> keys, float t)
        {
            int lo = LowerBound(keys, t);
            if (lo == 0) return keys[0].q;
            if (lo >= keys.Count) return keys[keys.Count - 1].q;
            PoseKey a = keys[lo - 1], b = keys[lo];
            float d = b.t - a.t;
            return d > 1e-6f ? NoteSwingPlanner.KeySlerp(a.q, b.q, Mathf.Clamp01((t - a.t) / d)) : b.q;
        }

        static int LowerBound(List<PoseKey> keys, float t)
        {
            int lo = 0, hi = keys.Count;
            while (lo < hi) { int mid = (lo + hi) >> 1; if (keys[mid].t < t) lo = mid + 1; else hi = mid; }
            return lo;
        }

        static int LowerBoundBomb(Bomb[] B, float t)
        {
            int lo = 0, hi = B.Length;
            while (lo < hi) { int mid = (lo + hi) >> 1; if (B[mid].t < t) lo = mid + 1; else hi = mid; }
            return lo;
        }
    }
}
