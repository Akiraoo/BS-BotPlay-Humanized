using System;
using System.Collections.Generic;
using UnityEngine;

namespace BotPlay
{
    /// <summary>
    /// 每一刀的切擊資料 (回放裡的 noteCutInfo): 前揮 / 後揮、切面離方塊中心的距離、提早多少切.
    /// 直接用照遊戲判定模擬的結果 (GameRules.Judge / EvalCut), 和伺服器重算 bot 回放的是同一套:
    /// 22 份伺服器回放逐刀核對, 前揮 / 後揮完全一樣, 切面距離差 0.0004 cm, 整張分數差 0.01% 以內.
    /// 遊戲內和 tools/ApModelTool generate 共用.
    /// </summary>
    public static class CutScorer
    {
        public struct Cut
        {
            public float timeDev;      // 提早切為正 (秒)
            public float before, after;
            public float dist;         // 米
            public float speed;        // 劍速 (米/秒)
            public float dirDev;       // 揮動方向偏離箭頭 (度)
            public Vector3 saberDir, point, normal;
            public int cutScore;       // 這一刀的分數 (不含倍率)
            public int maxScore;
        }

        /// <summary>按音符查切擊資料 (以物件身分比對, 和 BotPlayMath.NoteCoords 一樣)</summary>
        public static Dictionary<NoteData, Cut> Score(MotionFrames m)
        {
            var res = new Dictionary<NoteData, Cut>(new BotPlayMath.RefEq());
            if (m?.sim == null || m.count < 8) return res;
            var blades = new[] { new GameRules.Blade(m.leftPos, m.leftRot, m.t0, m.dt), new GameRules.Blade(m.rightPos, m.rightRot, m.t0, m.dt) };
            var plan = new Dictionary<NoteData, NoteSwingData>(new BotPlayMath.RefEq());
            foreach (var l in new[] { m.leftSwings, m.rightSwings }) if (l != null) foreach (var sw in l) if (sw.note != null) plan[sw.note] = sw;
            foreach (var s in m.sim)
            {
                int h = s.hand, k = s.frame; Vector3 c = s.pos, fwd = s.forward; float dev = s.dirDev;
                if (s.res != GameRules.CutResult.Good)
                {
                    // 模擬裡沒切好 (很少): 照規劃的時間和位置量, 事件仍然寫成切到
                    if (!plan.TryGetValue(s.note, out var sw)) continue;
                    h = s.note.colorType == ColorType.ColorA ? 0 : 1; c = sw.noteCenter; fwd = Vector3.forward; dev = 0f;
                    k = Mathf.Clamp(Mathf.RoundToInt((sw.time - m.t0) / m.dt), 2, m.count - 3);
                }
                var b = blades[h];
                var e = GameRules.EvalCut(b, k, c, fwd);
                var cut = new Cut
                {
                    timeDev = s.note.time - b.Time(k),
                    before = Mathf.Min(1f, e.before), after = Mathf.Min(1f, e.after),
                    dist = Mathf.Abs(e.dist), speed = b.spd[k], dirDev = dev,
                    saberDir = b.top[k] - b.top[k - 1], normal = b.nrm[k], point = c - b.nrm[k] * e.dist,
                };
                CutScore(s.note, cut.before, cut.after, cut.dist, out cut.cutScore, out cut.maxScore);
                res[s.note] = cut;
            }
            return res;
        }

        /// <summary>遊戲的計分: 前揮 0~70, 後揮 0~30, 準度 0~15 (離中心 0.3 m 以上 0 分); 滑條 / 鏈條的頭尾有固定分</summary>
        public static void CutScore(NoteData note, float before, float after, float dist, out int score, out int max)
        {
            int pre = Mathf.RoundToInt(70f * Mathf.Clamp01(before));
            int post = Mathf.RoundToInt(30f * Mathf.Clamp01(after));
            int acc = Mathf.RoundToInt(15f * (1f - Mathf.Clamp01(dist / 0.3f)));
            max = MotionGenerator.MaxCutScore(note.scoringType);
            switch (note.scoringType)
            {
                case NoteData.ScoringType.ArcHead: score = pre + 30 + acc; break;
                case NoteData.ScoringType.ArcTail: score = 70 + post + acc; break;
                case NoteData.ScoringType.ArcHeadArcTail:
                case NoteData.ScoringType.ChainHeadArcTail: score = 70 + 30 + acc; break;
                case NoteData.ScoringType.ChainHead: score = pre + acc; break;
                case NoteData.ScoringType.ChainLink:
                case NoteData.ScoringType.ChainLinkArcHead: score = 20; break;
                case NoteData.ScoringType.Ignore:
                case NoteData.ScoringType.NoScore: score = 0; break;
                default: score = pre + post + acc; break;
            }
        }
    }
}
