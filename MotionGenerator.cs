using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace BotPlay
{
    /// <summary>生成好的動作: 每幀的頭 / 左手 / 右手姿態 (手的位置已經是 BeatLeader 記錄的手柄位置)</summary>
    public sealed class MotionFrames
    {
        public float t0, dt;
        public int count;
        public Vector3[] headPos, leftPos, rightPos;
        public Quaternion[] headRot, leftRot, rightRot;
        public List<NoteSwingData> leftSwings, rightSwings;   // 規劃結果 (命中時間 / 位置)
        public GameRules.Judge judge;                         // 照遊戲判定的模擬器 (照這條頭部軌跡算好方塊的位置和朝向)
        public List<GameRules.NoteSim> sim;                   // 最後的動作模擬出來, 每顆方塊在哪一幀被切到 (CutScorer 用)
        public int bombHits;                                  // 最後的動作會撞到幾顆炸彈
    }

    /// <summary>
    /// 純動作生成 (揮刀規劃 + 頭 + 手), 不依賴 BeatLeader 和遊戲的譜面載入.
    /// 遊戲內由 BotPlayGenerator 呼叫; 遊戲外的 tools/ApModelTool generate 也直接編譯這個檔案, 兩邊結果一致.
    /// </summary>
    public static class MotionGenerator
    {
        // 回放裡記的裝置: Steam Frame (SteamVR / OpenXR), 144 Hz. 字串照真人 Steam Frame 回放的寫法, BeatLeader 才會認成 Steam Frame
        public static float Fps = 144f;
        public const string Platform = "steam", TrackingSystem = "OpenXR", Hmd = "\"Valve\"\"Deckard MP\"", Controller = "frame_controller";

        /// <summary>譜面沒填 NJS (0) 時遊戲按難度給的預設值</summary>
        public static float DefaultNjs(string difficulty) =>
            difficulty == "ExpertPlus" ? 16f : difficulty == "Expert" ? 12f : 10f;

        /// <summary>
        /// 反應時間 RT (方塊從出現到被切的時間) 和跳躍距離 JD, 公式同遊戲 (BeatmapObjectSpawnMovementData):
        /// 半跳拍數從 4 開始, 半跳距離超過 18 就減半, 再加上譜面的 offset, 最少 0.25 拍
        /// </summary>
        public static float ReactionTime(float njs, float bpm, float offset, out float jd)
        {
            if (bpm <= 0f) bpm = 120f;
            float spb = 60f / bpm;
            float hjd = 4f;
            while (njs * spb * hjd > 17.999f) hjd /= 2f;
            hjd += offset;
            if (hjd < 0.25f) hjd = 0.25f;
            float rt = hjd * spb;
            jd = 2f * njs * rt;
            return rt;
        }

        /// <summary>
        /// allNotes: 要切的方塊 (已按時間排序, 左手模式已映象); bombs / obstacles: 炸彈和牆.
        /// njs: 炸彈飛行速度; rt: 反應時間.
        /// </summary>
        /// <summary>照遊戲判定檢查後, 最多重新生成幾次修切錯 / 漏</summary>
        public static int RepairPasses = 3;
        static readonly List<(NoteData n, int hand, float tEnd, float clear)> _wrongHand = new List<(NoteData, int, float, float)>();

        public static MotionFrames Generate(List<NoteData> allNotes, List<NoteData> bombs, List<ObstacleData> obstacles,
                                            float njs, float rt, bool leftHanded, bool noArrows)
        {
            NoteSwingPlanner.SafeNotes.Clear(); NoteSwingPlanner.SafeNotesHard.Clear(); _wrongHand.Clear();
            GameRules.SetJumpLayers(allNotes, bombs);
            var avoid = GameRules.WithWalls(bombs, allNotes, out int walls);
            if (walls > 0) Plugin.Log?.Info($"[GameRules] 整排炸彈 {walls} 組: 劍從牆的另一側過 (假炸彈 {avoid.Count - bombs.Count} 顆, 只用來規劃)");
            MotionFrames m = null, best = null; int bestCost = int.MaxValue;
            for (int pass = 0; ; pass++)
            {
                m = GenerateOnce(allNotes, bombs, avoid, obstacles, njs, rt, leftHanded, noArrows);
                if (!GameRules.NoteCheck) return m;
                int nb = 0, nm = 0, added = 0;
                bool last = pass >= RepairPasses;
                foreach (var r in m.sim)
                {
                    if (r.res == GameRules.CutResult.Good) continue;
                    if (r.res == GameRules.CutResult.Bad) nb++; else nm++;
                    Plugin.Log?.Debug($"[GameRules] 第 {pass + 1} 次 {(r.res == GameRules.CutResult.Bad ? "切錯" : "漏")} t={r.note.time:F2} {(r.note.colorType == ColorType.ColorA ? "L" : "R")} ({r.note.lineIndex},{(int)r.note.noteLineLayer}) {r.why} | 自己的劍最近 {GameRules.Closest(m, r.note, r.note.colorType == ColorType.ColorA ? 0 : 1, -0.15f, 0.06f, njs, rt)}");
                    if (last) continue;
                    // 方塊時間之後才被別隻手碰到 = 這隻手自己沒切到 (別隻手只是後來掃過), 當成漏處理
                    if (r.res == GameRules.CutResult.Bad && r.why == "saber" && r.time < r.note.time - 0.005f)
                    {
                        // 別隻手的劍先碰到: 那隻手在方塊被切之前要離它遠一點
                        bool dup = false; foreach (var w in _wrongHand) if (ReferenceEquals(w.n, r.note)) dup = true;
                        if (!dup) { _wrongHand.Add((r.note, r.hand, r.note.time, GameRules.WrongNoteClear)); added++; }
                    }
                    else if (NoteSwingPlanner.SafeNotes.Add(r.note) || NoteSwingPlanner.SafeNotesHard.Add(r.note)) added++;
                }
                Plugin.Log?.Info($"[GameRules] 方塊 (遊戲判定, 第 {pass + 1} 次): 切錯 {nb}, 漏 {nm}, 撞炸彈 {m.bombHits}");
                // 每次重做的策略不同, 留失誤最少的那一次, 不一定是最後一次
                if (nb + nm + m.bombHits < bestCost) { best = m; bestCost = nb + nm + m.bombHits; }
                if (m.bombHits > 0 && !last)
                {
                    // 會撞到的炸彈: 前後那幾刀改用保守的切法再試
                    var hit = new List<NoteData>(); GameRules.CountBombHits(m, bombs, njs, rt, GameRules.BombRadius, out _, hit);
                    foreach (var n in allNotes) foreach (var b in hit)
                        if (Mathf.Abs(n.time - b.time) < 0.3f && (NoteSwingPlanner.SafeNotes.Add(n) || NoteSwingPlanner.SafeNotesHard.Add(n))) { added++; break; }
                }
                if (nb + nm + m.bombHits == 0 || pass >= RepairPasses || added == 0) return best;
            }
        }

        static MotionFrames GenerateOnce(List<NoteData> allNotes, List<NoteData> bombs, List<NoteData> avoid, List<ObstacleData> obstacles,
                                            float njs, float rt, bool leftHanded, bool noArrows)
        {
            float startTime = 0f;
            float endTime = allNotes.Count > 0 ? allNotes.Max(n => n.time) + 2.5f : 60f;
            if (obstacles.Count > 0) endTime = Math.Max(endTime, obstacles.Max(o => o.time + o.duration) + 2.0f);

            var leftNotes = allNotes.Where(n => n.colorType == ColorType.ColorA).ToList();
            var rightNotes = allNotes.Where(n => n.colorType == ColorType.ColorB).ToList();

            // 炸彈飛行速度 = 這張譜的 NJS (米/歌曲秒); 揮刀時機要看得見方塊才行: 預揮最遠點不早於 (RT - 感知延遲)
            BombAvoider.BombSpeed = njs;
            SwingTemplates.Pace = SwingTemplates.PaceByNjs ? SwingTemplates.PaceFor(njs) : 1f;   // 慢譜揮得慢, 快譜揮得快 (模型的揮刀節奏習慣)
            Plugin.Log?.Info($"Swing pace x{SwingTemplates.Pace:F2} (NJS {njs})");
            NoteSwingPlanner.ReactionTime = rt;

            var leftSwings = NoteSwingPlanner.PlanSwings(leftNotes, avoid, BotPlayMath.LeftWristBase, true, noArrows);
            var rightSwings = NoteSwingPlanner.PlanSwings(rightNotes, avoid, BotPlayMath.RightWristBase, false, noArrows);

            var leftCtx = new HandMotionContext(leftSwings, avoid, 0.37f);
            var rightCtx = new HandMotionContext(rightSwings, avoid, 0.71f);

            float dt = 1f / Fps;
            int totalFrames = (int)Math.Ceiling((endTime - startTime) * Fps);
            var m = new MotionFrames
            {
                t0 = startTime, dt = dt, count = totalFrames,
                headPos = new Vector3[totalFrames], headRot = new Quaternion[totalFrames],
                leftPos = new Vector3[totalFrames], leftRot = new Quaternion[totalFrames],
                rightPos = new Vector3[totalFrames], rightRot = new Quaternion[totalFrames],
                leftSwings = leftSwings, rightSwings = rightSwings,
            };

            // 頭: 目標姿態用臨界阻尼彈簧平滑 (原本躲牆時頭是瞬移的), 再疊加待機微動.
            // 先把整條頭部軌跡算出來, 手要跟著身體一起移動
            var headTarget0 = PoseCalculator.CalculateHeadTarget(startTime, obstacles, leftHanded);
            Vector3 headPos = headTarget0.position, headPosVel = Vector3.zero;
            float headPitch = headTarget0.pitch, headPitchVel = 0f;
            float headRoll = headTarget0.roll, headRollVel = 0f;
            const float headSmooth = 0.07f;
            var bodyArr = new Vector3[totalFrames];
            var sway = UseSway ? ModelManager.Current?.style?.sway : null;
            if (sway?.kernel == null || sway.residual == null || sway.bands == null) sway = null;
            var basePitch = sway != null ? new float[totalFrames] : null;
            var baseRoll = sway != null ? new float[totalFrames] : null;
            for (int i = 0; i < totalFrames; i++)
            {
                float t = startTime + i * dt;
                var ht = PoseCalculator.CalculateHeadTarget(t, obstacles, leftHanded);
                headPos = Vector3.SmoothDamp(headPos, ht.position, ref headPosVel, headSmooth, float.PositiveInfinity, dt);
                headPitch = Mathf.SmoothDamp(headPitch, ht.pitch, ref headPitchVel, headSmooth, float.PositiveInfinity, dt);
                headRoll = Mathf.SmoothDamp(headRoll, ht.roll, ref headRollVel, headSmooth, float.PositiveInfinity, dt);
                if (sway != null)
                {
                    // 模型有學到的晃動: 先記下躲牆 / 蹲牆的基本姿態, 手生成完再疊加 (頭會跟著手晃)
                    m.headPos[i] = headPos; basePitch[i] = headPitch; baseRoll[i] = headRoll;
                }
                else
                {
                    var head = PoseCalculator.ApplyHeadIdle(t, headPos, headPitch, headRoll);
                    m.headPos[i] = head.position;
                    m.headRot[i] = head.rotation;
                }
                // 身體平移 = 頭相對基準位置的偏移 (躲牆往旁邊靠/蹲下時, 肩膀和手也一起移動, 只是幅度小一點)
                var off = headPos - HumanModel.HeadBase;
                bodyArr[i] = new Vector3(off.x * PoseCalculator.BodyFollowX, off.y * PoseCalculator.BodyFollowY, off.z * PoseCalculator.BodyFollowX);
            }
            Vector3 BodyOffset(float t)
            {
                float u = (t - startTime) / dt;
                if (u <= 0f) return bodyArr[0];
                if (u >= totalFrames - 1) return bodyArr[totalFrames - 1];
                int i0 = (int)u;
                return Vector3.Lerp(bodyArr[i0], bodyArr[i0 + 1], u - i0);
            }
            leftCtx.bodyOffset = BodyOffset;
            rightCtx.bodyOffset = BodyOffset;

            // 手: 整條軌道一次生成 (要做時間上的平滑, 不能逐幀獨立算)
            PoseCalculator.BuildHandTrack(startTime, dt, totalFrames, leftSwings, avoid, true, leftCtx, m.leftPos, m.leftRot);
            PoseCalculator.BuildHandTrack(startTime, dt, totalFrames, rightSwings, avoid, false, rightCtx, m.rightPos, m.rightRot);

            int noiseSeed = unchecked(allNotes.Count * 7919 + (int)(endTime * 1000f));
            if (sway != null) ApplySway(m, sway, basePitch, baseRoll, new System.Random(noiseSeed));

            // 前揮 / 後揮不夠的刀: 把折返點拉遠 (照遊戲的算法量, 在躲頭 / 躲炸彈之前)
            m.judge = new GameRules.Judge(m, allNotes, njs, rt, noArrows);
            CutRefiner.Extend(m);

            // 炸彈: 劍身離炸彈太近時以手腕為軸推開 (規劃時已經躲過, 這裡處理最後的手臂動作 / 晃動造成的誤差)
            (float t, Vector3 p)[] bl = null; float[] bt = null;
            void BombPass()
            {
                if (bl == null) return;
                for (int i = 0; i < totalFrames; i++)
                {
                    float t = startTime + i * dt;
                    m.leftRot[i] = AvoidBombs(t, m.leftPos[i], m.leftRot[i], bl, bt, leftCtx.hitTimes);
                    m.rightRot[i] = AvoidBombs(t, m.rightPos[i], m.rightRot[i], bl, bt, rightCtx.hitTimes);
                }
            }
            if (avoid != null && avoid.Count > 0)
            {
                bl = avoid.Select(b => (t: b.time, p: BotPlayMath.GetNotePos(b))).OrderBy(b => b.t).ToArray();
                bt = bl.Select(b => b.t).ToArray();
            }
            BombPass();

            // 劍別穿過頭: 劍身離頭心太近時, 以手腕為軸把劍往外推 (只動指向頭的那些幀, 其他方向的收勢幅度不受影響)
            // 推開的方向每隻手各自記住, 而且轉向有速度上限: 劍 / 劍柄剛好穿過頭心 / 眼睛時, 原始的推開方向會一幀內翻到另一側
            // (ranked 144 張批次測試: 一幀內 50~150° 的跳動幾乎都是這個), 這樣會改成從原本那側繞過去
            var headL = new PushState(); var headR = new PushState();
            for (int i = 0; i < totalFrames; i++)
            {
                Vector3 hc = m.headPos[i] - m.headRot[i] * new Vector3(0f, 0f, HeadCenterBack);
                m.leftRot[i] = AvoidHead(m.leftPos[i], m.leftRot[i], hc, m.headRot[i], -1f, ref headL, dt);
                m.rightRot[i] = AvoidHead(m.rightPos[i], m.rightRot[i], hc, m.headRot[i], 1f, ref headR, dt);
            }
            // 劍柄別插進眼睛: 劍柄 (手腕 ~ 控制器前 5 cm) 離頭顯太近時, 把整隻手往外推
            AvoidEyes(m.leftPos, m.leftRot, m.headPos, -1f, dt);
            AvoidEyes(m.rightPos, m.rightRot, m.headPos, 1f, dt);

            // 躲頭 / 躲眼可能把劍推向炸彈 (ranked 批次: 587555CF 劍離炸彈 10 cm): 再推一次炸彈
            BombPass();

            // 回放記錄的是手柄位置: 手腕往劍的方向前移 PommelOffset
            var pommelOffset = new Vector3(0f, 0f, HumanModel.PommelOffset);
            for (int i = 0; i < totalFrames; i++)
            {
                m.leftPos[i] = m.leftPos[i] + (m.leftRot[i] * pommelOffset);
                m.rightPos[i] = m.rightPos[i] + (m.rightRot[i] * pommelOffset);
            }

            var jit = UseJitter ? ModelManager.Current?.style?.jitter : null;
            if (jit?.posSpeed?.Length >= 2 && jit.posRms?.Length >= 2 && jit.rotSpeed?.Length >= 2 && jit.rotRms?.Length >= 6)
            {
                var rng = new System.Random(noiseSeed + 1);
                ApplyJitter(m.leftPos, m.leftRot, leftCtx.hitTimes, jit, 0, m.t0, dt, rng);
                ApplyJitter(m.rightPos, m.rightRot, rightCtx.hitTimes, jit, 1, m.t0, dt, rng);
            }

            // 最後一道: 照遊戲本體的判定 (劍掃過的區域 vs 半徑 0.18 的炸彈, 只到 note.time) 檢查, 太近就把劍轉開.
            // 前面的躲避用的是自己的近似 (手腕 + 1.6 m 劍、炸彈深度 0.72、飛過去之後也算), 和遊戲有出入 (Myths E+ 221.15 s 撞到)
            // 別隻手的方塊 (照遊戲判定被這隻手先碰到, 會切錯): 把劍轉開
            // 推完再把每一刀的切面拉到方塊中心; 拉回來又碰到炸彈的話再推一次, 還是不行就不管準度 (炸彈優先)
            for (int r = 0; ; r++)
            {
                if (_wrongHand.Count > 0) GameRules.Push(m, _wrongHand, njs, rt);
                var (stuck, pushes) = GameRules.AvoidBombs(m, bombs, njs, rt);
                if (r == 2) { m.bombHits = stuck; break; }
                float off = CutRefiner.Refine(m);
                int hits = m.bombHits = GameRules.CountBombHits(m, bombs, njs, rt, GameRules.BombRadius, out float bmin);
                Plugin.Log?.Info($"[CutRefiner] 切面離中心平均 {off * 100f:F2} cm; 炸彈 (遊戲判定): 推開 {pushes} 次, 仍會撞 {hits}, 最近 {bmin * 100f:F0} cm");
                // 拉回中心之後, 別隻手的劍又碰到那顆方塊的話也要再推一次
                bool wrong = _wrongHand.Count > 0 && m.judge.Simulate().Exists(s => s.res == GameRules.CutResult.Bad && s.why == "saber" && _wrongHand.Exists(w => ReferenceEquals(w.n, s.note)));
                if (hits <= stuck && !wrong) break;
            }
            m.sim = m.judge.Simulate();
            return m;
        }

        // ================= 學到的頭部晃動 / 手部抖動 =================
        // 手部抖動 (style.jitter) 預設不加: 作者的決定 (2026-12-25), 切的路徑要穩, 機器人不需要手抖
        public static bool UseSway = true, UseJitter = false;
        public static float JitterHitClear = 0.006f, JitterHitFade = 0.020f;
        public static float JitterRotGain = 1.6f;   // 轉動抖動的校正: 命中前後淡出 + 速度平滑削掉峰值, 照表加出來用訓練器的方法量只剩約 60%   // 命中前後這麼久 (秒) 內不抖, 再用這麼久淡入

        /// <summary>
        /// 頭 = 躲牆的基本姿態 + kernel·(手柄位置的帶通) + 各頻段的隨機晃動. 和訓練器 (MotionNoiseTrainer) 同樣的濾波器和座標
        /// </summary>
        static void ApplySway(MotionFrames m, Core.SwayStyle sw, float[] basePitch, float[] baseRoll, System.Random rng)
        {
            int n = m.count; double fs = 1.0 / m.dt;
            var pommel = new Vector3(0f, 0f, HumanModel.PommelOffset);
            var hb = new double[6][];
            for (int c = 0; c < 6; c++)
            {
                var x = new double[n];
                for (int i = 0; i < n; i++)
                {
                    var p = c < 3 ? m.leftPos[i] + m.leftRot[i] * pommel : m.rightPos[i] + m.rightRot[i] * pommel;
                    x[i] = 1000.0 * (c % 3 == 0 ? p.x : c % 3 == 1 ? p.y : p.z);
                }
                hb[c] = Core.SignalFilter.BandPass(x, sw.bandLo, sw.bandHi, fs);
            }
            int nl = 2 * sw.lagCount + 1, nf = 6 * nl;
            int nb = sw.bands.Length - 1;
            var add = new double[6][];
            for (int o = 0; o < 6; o++)
            {
                var y = new double[n];
                for (int c = 0; c < 6; c++)
                    for (int l = 0; l < nl; l++)
                    {
                        double w = sw.kernel[o * nf + c * nl + l];
                        if (w == 0) continue;
                        double lagT = (l - sw.lagCount) * sw.lagStep;
                        var src = hb[c];
                        for (int i = 0; i < n; i++)
                        {
                            double u = i - lagT * fs;   // 手(t - lag)
                            int i0 = (int)Math.Floor(u); double f = u - i0;
                            double v = i0 < 0 ? src[0] : i0 >= n - 1 ? src[n - 1] : src[i0] + (src[i0 + 1] - src[i0]) * f;
                            y[i] += w * v;
                        }
                    }
                for (int b = 0; b < nb; b++)
                {
                    double amp = sw.residual[o * nb + b];
                    if (amp <= 0 || sw.bands[b] >= 0.45 * fs) continue;
                    var nz = Core.SignalFilter.BandNoise(n, sw.bands[b], sw.bands[b + 1], fs, rng);
                    for (int i = 0; i < n; i++) y[i] += amp * nz[i];
                }
                add[o] = y;
            }
            for (int i = 0; i < n; i++)
            {
                m.headPos[i] += new Vector3((float)add[0][i], (float)add[1][i], (float)add[2][i]) * 0.001f;
                m.headRot[i] = Quaternion.Euler(basePitch[i] + (float)add[4][i], (float)add[3][i], baseRoll[i] + (float)add[5][i]);
            }
        }

        /// <summary>手柄的細小抖動: 每個軸的均方根照模型的速度查表 (位置 mm vs m/s, 旋轉 度 vs 度/秒); 命中前後淡出</summary>
        static void ApplyJitter(Vector3[] pos, Quaternion[] rot, float[] hits, Core.JitterStyle jt, int h, float t0, float dt, System.Random rng)
        {
            int n = pos.Length; double fs = 1.0 / dt;
            var sp = new double[n]; var aw = new double[n];
            for (int i = 1; i < n; i++)
            {
                sp[i] = (pos[i] - pos[i - 1]).magnitude * fs;
                aw[i] = Quaternion.Angle(rot[i - 1], rot[i]) * fs;
            }
            if (n > 1) { sp[0] = sp[1]; aw[0] = aw[1]; }
            sp = Core.SignalFilter.LowPass(sp, 3, fs); aw = Core.SignalFilter.LowPass(aw, 3, fs);
            var np = new double[3][]; var nr = new double[3][];
            for (int a = 0; a < 3; a++) { np[a] = Core.SignalFilter.BandNoise(n, jt.lo, jt.hi, fs, rng); nr[a] = Core.SignalFilter.BandNoise(n, jt.lo, jt.hi, fs, rng); }
            int hc = 0;
            for (int i = 0; i < n; i++)
            {
                float t = t0 + i * dt;
                while (hc + 1 < hits.Length && hits[hc + 1] <= t) hc++;
                float d = float.MaxValue;
                if (hits.Length > 0) { d = Math.Abs(hits[hc] - t); if (hc + 1 < hits.Length) d = Math.Min(d, Math.Abs(hits[hc + 1] - t)); }
                float w = Mathf.Clamp01((d - JitterHitClear) / JitterHitFade); w = w * w * (3f - 2f * w);
                if (w <= 0f) continue;
                double ap = Core.JitterStyle.Lookup(jt.posSpeed[h], jt.posRms[h], (float)sp[i]) * 0.001 * w;
                pos[i] += new Vector3((float)(np[0][i] * ap), (float)(np[1][i] * ap), (float)(np[2][i] * ap));
                var e = new float[3];
                for (int a = 0; a < 3; a++) e[a] = (float)(nr[a][i] * Core.JitterStyle.Lookup(jt.rotSpeed[h], jt.rotRms[h * 3 + a], (float)aw[i]) * JitterRotGain * w);
                rot[i] = rot[i] * Quaternion.Euler(e[0], e[1], e[2]);
            }
        }

        public static float BombClear = 0.21f;       // 劍身離炸彈中心至少這麼遠 (原本 0.26 + 0.08: 推得太遠, 炸彈旁邊的方塊揮不下去)
        public static float BombClearSoft = 0.03f;

        static Quaternion AvoidBombs(float t, Vector3 wrist, Quaternion rot, (float t, Vector3 p)[] bl, float[] bt, float[] hits)
        {
            // 命中前後不動 (要切到方塊)
            int h = Array.BinarySearch(hits, t); if (h < 0) h = ~h;
            if ((h < hits.Length && hits[h] - t < 0.04f) || (h > 0 && t - hits[h - 1] < 0.04f)) return rot;
            float reach = BombAvoider.SaberLen + BombClear + BombClearSoft;
            float tMin = t - (BombAvoider.BombHitZ - wrist.z + reach) / BombAvoider.BombSpeed;   // 炸彈 z = HitZ + v (tb - t)
            float tMax = t + (wrist.z + reach - BombAvoider.BombHitZ) / BombAvoider.BombSpeed;
            int i0 = Array.BinarySearch(bt, tMin); if (i0 < 0) i0 = ~i0;
            for (int pass = 0; pass < 2; pass++)
                for (int i = i0; i < bl.Length && bl[i].t <= tMax; i++)
                {
                    Vector3 c = bl[i].p; c.z = BombAvoider.BombHitZ + BombAvoider.BombSpeed * (bl[i].t - t);
                    rot = PushAway(wrist, rot, c, BombAvoider.SaberStart, BombAvoider.SaberLen, BombClear, BombClearSoft);
                }
            return rot;
        }

        // 以手腕為軸轉動劍, 讓劍身 (手腕往前 s0..s1) 離 c 至少 clear (從 clear+soft 開始平滑地推)
        static Quaternion PushAway(Vector3 wrist, Quaternion rot, Vector3 c, float s0, float s1, float clear, float soft)
        {
            Vector3 f = rot * Vector3.forward;
            Vector3 v = c - wrist;
            float along = Vector3.Dot(v, f);
            if (along <= s0 || along >= s1 + clear + soft) return rot;
            Vector3 perp = v - f * along;
            float d = perp.magnitude, dist = v.magnitude;
            float past = Mathf.Max(0f, along - s1);                       // 在劍尖外面: 最近點是劍尖
            float dSeg = Mathf.Sqrt(d * d + past * past);
            if (dSeg >= clear + soft || dist < 1e-3f) return rot;
            float wantSeg = clear + soft * Mathf.Exp((dSeg - clear) / soft - 1f);
            float want = Mathf.Sqrt(Mathf.Max(0f, wantSeg * wantSeg - past * past));   // 需要的垂直距離
            if (want <= d) return rot;
            Vector3 away = d > 1e-5f ? -perp / d : Vector3.Cross(f, Vector3.up).normalized;
            float delta = Mathf.Asin(Mathf.Clamp01(want / dist)) - Mathf.Asin(Mathf.Clamp01(d / dist));
            Vector3 axis = Vector3.Cross(f, away);
            if (axis.sqrMagnitude < 1e-10f) return rot;
            return Quaternion.AngleAxis(delta * Mathf.Rad2Deg, axis.normalized) * rot;
        }

        public const float HeadCenterBack = 0.08f;   // 頭心在頭顯 (眼睛) 後方多遠
        public static float HeadClear = 0.20f;       // 劍身離頭心至少這麼遠 (頭半徑約 0.1 m; 真人上揮收勢時最近的 10% 約 21.6 cm)
        public static float HeadClearSoft = 0.06f;   // 從 HeadClear + 這個 開始平滑地推開
        const float BladeLen = 1.6f;                 // 手腕到劍尖

        public static float EyeClear = 0.19f;       // 劍柄離眼睛 (頭顯位置) 至少這麼遠 (生成的上揮收勢劍柄會停在臉正前方; 真人靠近時是在頭的旁邊)
        public static float EyeClearSoft = 0.05f;
        const float EyeEase = 0.035f;                // 推開的量在這麼長 (秒) 的時間裡平滑變化
        const float HiltFront = 0.05f;               // 劍柄算到控制器前方多遠

        public static float PushTurnRate = 720f;   // 推開方向最快每秒轉幾度 (180° 約 0.25 秒繞過去)
        public static float PushFarRate = 2880f;   // 已經離開頭 / 眼睛附近時追回原始方向的速度 (不然會一直扭著揮刀)

        /// <summary>躲頭 / 躲眼 正在推的方向 (單位向量); active = 還在推 (或推開方向還沒轉回原始方向)</summary>
        struct PushState { public bool active; public Vector3 dir; }

        // 把 cur 往 raw 轉, 每幀最多轉 maxDeg 度 (都垂直於 axis 時就是繞 axis 轉)
        static Vector3 TurnToward(Vector3 cur, Vector3 raw, float maxDeg)
        {
            float ang = Vector3.Angle(cur, raw);
            if (ang <= maxDeg || ang < 1e-3f) return raw;
            Vector3 ax = Vector3.Cross(cur, raw);
            if (ax.sqrMagnitude < 1e-10f) return cur;   // 正好相反: 這幀先不轉 (下一幀 raw 一動就有方向)
            return Quaternion.AngleAxis(maxDeg, ax.normalized) * cur;
        }

        /// <summary>
        /// 劍柄別插進眼睛: 離頭顯太近的每一段, 整段固定往一個方向把手讓開, 讓多少平滑地變化.
        /// 原本逐幀決定往哪推: 手從臉前面由上往下經過時方向會翻面, 手一幀跳 40 公分 (Farewell E+ 左手 ↑ 接 ↓). side: 這隻手在哪一側 (-1 左, 1 右)
        /// </summary>
        static void AvoidEyes(Vector3[] pos, Quaternion[] rot, Vector3[] headPos, float side, float dt)
        {
            int n = pos.Length; float c = EyeClear, z = EyeClearSoft;
            // 劍柄 (手腕 ~ 控制器前 HiltFront) 離頭顯最近的點, 相對頭顯
            Vector3 Rel(int i)
            {
                Vector3 ab = rot[i] * Vector3.forward * (HumanModel.PommelOffset + HiltFront);
                return pos[i] + ab * Mathf.Clamp01(Vector3.Dot(headPos[i] - pos[i], ab) / ab.sqrMagnitude) - headPos[i];
            }
            // 沿 e 要推多遠才夠: |v + m e| = want (d = c + z 時 want = d, 斜率 1 平滑接上)
            float Need(Vector3 v, Vector3 e)
            {
                float d = v.magnitude; if (d >= c + z) return 0f;
                float want = c + z * Mathf.Exp((d - c) / z - 1f), k = Vector3.Dot(v, e);
                return Mathf.Max(0f, -k + Mathf.Sqrt(Mathf.Max(0f, k * k - d * d + want * want)));
            }
            var dirs = new List<Vector3>();
            for (int az = 0; az < 360; az += 30) foreach (float el in new[] { 0f, 30f, 60f })
                dirs.Add(Quaternion.AngleAxis(az, Vector3.forward) * new Vector3(Mathf.Cos(el * Mathf.Deg2Rad), 0f, Mathf.Sin(el * Mathf.Deg2Rad)));   // 只往前方 / 旁邊 / 上下推, 不往後推進臉裡
            dirs.Add(Vector3.forward);

            int w = Mathf.Max(1, Mathf.RoundToInt(EyeEase / dt)), join = Mathf.RoundToInt(0.06f / dt);
            for (int i = 0; i < n;)
            {
                if (Rel(i).magnitude >= c + z) { i++; continue; }
                int s = i, e = i;   // 一段: 中間離開不到 0.06 秒的算同一段
                for (int j = i + 1; j < n && j - e <= join; j++) if (Rel(j).magnitude < c + z) e = j;
                // 整段用同一個方向, 挑推最少的; 差不多時往手自己那一側
                Vector3 best = Vector3.forward; float bestCost = float.MaxValue;
                foreach (var d in dirs)
                {
                    float mx = 0f, sum = 0f;
                    for (int j = s; j <= e; j++) { float q = Need(Rel(j), d); mx = Mathf.Max(mx, q); sum += q; }
                    float cost = mx + 0.3f * sum / (e - s + 1) - 0.01f * d.x * side;
                    if (cost < bestCost) { bestCost = cost; best = d; }
                }
                // 先往前後各撐開 w 幀取最大, 再用同樣寬度的 Hann 窗平均: 平滑而且每一幀都不會推得比需要的少
                int a = Mathf.Max(0, s - 2 * w), b = Mathf.Min(n - 1, e + 2 * w), len = b - a + 1;
                var need = new float[len]; var ext = new float[len];
                for (int j = a; j <= b; j++) need[j - a] = j >= s && j <= e ? Need(Rel(j), best) : 0f;
                for (int j = 0; j < len; j++) for (int k = Mathf.Max(0, j - w); k <= Mathf.Min(len - 1, j + w); k++) ext[j] = Mathf.Max(ext[j], need[k]);
                for (int j = 0; j < len; j++)
                {
                    float acc = 0f, ws = 0f;
                    for (int k = -w; k <= w; k++) { float h = 0.5f + 0.5f * Mathf.Cos(Mathf.PI * k / (w + 1)); ws += h; if (j + k >= 0 && j + k < len) acc += h * ext[j + k]; }
                    pos[a + j] += best * (acc / ws);
                }
                i = e + 1;
            }
        }

        /// <summary>
        /// 劍正好指著頭心時 "往哪邊推" 沒有定義 (劍的指向在 垂直於 手腕->頭心 平面上的分量 ~ 0), 一點點待機微動就讓推開方向整圈亂轉:
        /// awful E+ 1:03 右手上切後停在頭上, 劍繞著頭轉了一圈多. 所以推開方向加一點偏好 = 往這隻手那側 + 往上 (真人上揮收勢停在頭的同側上方),
        /// 劍明顯偏一邊時 (分量 &gt;&gt; 這個) 照原本的方向推
        /// </summary>
        public static float HeadPushBias = 0.3f;
        public static float HeadPushDegenerate = 0.35f;   // 劍和 手腕->頭心 的夾角 sin 小於這個 (約 20°) 才算 "正對頭心"

        static Quaternion AvoidHead(Vector3 wrist, Quaternion rot, Vector3 hc, Quaternion headRot, float handSide, ref PushState st, float dt)
        {
            Vector3 f = rot * Vector3.forward;
            Vector3 v = hc - wrist;
            float dist = v.magnitude;
            float along = Vector3.Dot(v, f);
            float c = HeadClear, z = HeadClearSoft;
            bool inSeg = along > 0f && along < BladeLen;              // 頭在劍的後面或劍尖外面: 線段最近點是端點, 不會更近
            Vector3 perp = v - f * along;
            float d = perp.magnitude;
            bool near = inSeg && d < c + z && dist > 1e-3f;
            if (!st.active && !near) return rot;
            if (dist < 1e-3f) return rot;
            Vector3 h = v / dist;
            // 推開方向 = 劍的指向在 "垂直於 手腕->頭心" 平面上的分量 (就是原本的 -perp 方向)
            Vector3 raw = f - h * Vector3.Dot(f, h);
            // 只在劍幾乎正對頭心時 (原本的推開方向不穩定) 才加偏好; 劍明顯偏一邊、或已經離開頭附近時照原本的方向
            float degen = near ? 1f - BotPlayMath.SmoothStep(raw.magnitude / HeadPushDegenerate) : 0f;
            if (degen > 0f)
            {
                Vector3 pref = headRot * new Vector3(handSide, 0.7f, 0f);
                pref -= h * Vector3.Dot(pref, h);
                if (pref.sqrMagnitude > 1e-6f) raw += pref.normalized * (HeadPushBias * degen);
            }
            if (raw.sqrMagnitude > 1e-8f) raw.Normalize();
            else raw = st.active ? st.dir : Vector3.Cross(f, Vector3.up).normalized;
            if (!st.active) { st.active = true; st.dir = raw; }
            else
            {
                Vector3 pd = st.dir - h * Vector3.Dot(st.dir, h);   // 頭和手腕會動: 先投影回目前的平面
                st.dir = pd.sqrMagnitude > 1e-8f ? pd.normalized : raw;
                st.dir = TurnToward(st.dir, raw, (near ? PushTurnRate : PushFarRate) * dt).normalized;
            }
            if (!near && Vector3.Angle(st.dir, raw) < 2f) { st.active = false; return rot; }
            // 劍和 手腕->頭心 的夾角: 原始 theta, 需要 thetaWant (d = dist sin theta)
            float theta = Mathf.Acos(Mathf.Clamp(Vector3.Dot(f, h), -1f, 1f));
            float thetaOut = theta;
            if (near)
            {
                float want = c + z * Mathf.Exp((d - c) / z - 1f);       // d = c+z 時 want = d, 斜率 1 平滑接上; d -> 0 時 want -> c + z/e
                thetaOut = Mathf.Max(theta, Mathf.Asin(Mathf.Clamp01(want / dist)));   // 手腕離頭比 want 還近時 asin 取 90°
            }
            Vector3 fOut = (h * Mathf.Cos(thetaOut) + st.dir * Mathf.Sin(thetaOut)).normalized;
            return Quaternion.FromToRotation(f, fOut) * rot;
        }

        /// <summary>BeatLeader 用 "時間 + 音符 ID" 匹配事件: ID = (計分型別+2)*10000 + 列*1000 + 層*100 + 顏色*10 + 方向</summary>
        public static int NoteId(NoteData n, bool noArrows)
        {
            int dir = noArrows ? (int)NoteCutDirection.Any : (int)n.cutDirection;
            return ((int)n.scoringType + 2) * 10000 + n.lineIndex * 1000 + (int)n.noteLineLayer * 100 + (int)n.colorType * 10 + dir;
        }

        /// <summary>每種計分型別的滿分 (鏈條頭 85, 鏈條切片 20, 其餘 115)</summary>
        public static int MaxCutScore(NoteData.ScoringType t)
        {
            switch (t)
            {
                case NoteData.ScoringType.ChainHead: return 85;
                case NoteData.ScoringType.ChainLink:
                case NoteData.ScoringType.ChainLinkArcHead: return 20;
                case NoteData.ScoringType.Ignore:
                case NoteData.ScoringType.NoScore: return 0;
                default: return 115;
            }
        }
    }
}
