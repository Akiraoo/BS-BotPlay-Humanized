using System.Collections.Generic;
using UnityEngine;
#if !BOTPLAY_STANDALONE
using BLVector3 = BeatLeader.Models.Replay.Vector3;
using BLQuaternion = BeatLeader.Models.Replay.Quaternion;
#endif

namespace BotPlay
{
    public static class BotPlayMath
    {
        public const float BaseHeadHeight = 1.50f;   // 舊模型 (沒有身高資料) 的預設值, 也是下面方塊高度的基準身高
        public const float DuckHeadHeight = 1.00f;

        // 身高 (來自模型): 設定身高決定方塊和牆的上下位置 (每高 1 m 上移 0.5 m, 真人回放實測), 頭高是真人身體的高度
        public static float PlayerHeight { get { var b = ModelManager.Current?.body; return b != null && b.height > 1f ? b.height : BaseHeadHeight; } }
        public static float HeadHeight { get { var b = ModelManager.Current?.body; return b != null && b.headHeight > 1f ? b.headHeight : BaseHeadHeight; } }
        public static float NoteYOffset => 0.5f * (PlayerHeight - BaseHeadHeight);
        // 伺服器重算 bot 回放 (115 E+) 的切面距離, 方塊中心比上面的公式低約 2 cm 時最吻合 (下 / 中 / 上排 -2 / -1 / -4.5 cm)
        public static float NoteYAdjust = -0.02f;
        // 蹲下時頭的高度; 模型有蹲牆習慣時, 下降量按 "這個模型 / 作者參考值 0.56 m" 的比例調整
        public static float DuckHeight
        {
            get
            {
                float def = DuckHeadHeight + NoteYOffset;
                var d = ModelManager.Current?.style?.duck;
                if (d == null || d.depth <= 0.05f) return def;
                float drop = (HeadHeight - def) * Mathf.Clamp(d.depth / 0.56f, 0.3f, 1.6f);
                return HeadHeight - drop;
            }
        }
        public const float CutDistanceZ = 1.50f;

        // 手的基準位置 (劍指向正前方附近時手柄所在處), 來自 HumanModel 的真人統計.
        // 實際手腕位置隨劍的指向移動, 見 HumanModel.WristFor
        public static Vector3 LeftWristBase => HumanModel.HandBase(true);
        public static Vector3 RightWristBase => HumanModel.HandBase(false);

        // ================= 平滑噪聲 (待機微動) =================
        // 幾個不成倍數的正弦疊加, 輸出約 [-1, 1], 連續且平滑, 不需要隨機數狀態
        public static float Noise(float t, float seed)
        {
            return 0.5f * Mathf.Sin(t * 1.37f + seed * 12.9898f)
                 + 0.3f * Mathf.Sin(t * 2.71f + seed * 78.233f)
                 + 0.2f * Mathf.Sin(t * 5.03f + seed * 37.719f);
        }

        /// <summary>
        /// 手的待機微動: 頻率比 Noise 高 (0.5~3.7 Hz). 按真人 replay 長間隔中段校準:
        /// 真人劍指向角速度中位 40°/s, 偏離平均方向 5°; 手的移動 0.20 m/s, 偏離 3.6 cm.
        /// 振幅 9° 時角速度中位 41°/s, 偏離 4°; 位置振幅 5 cm 時 0.21 m/s, 3 cm.
        /// </summary>
        public static float HandNoise(float t, float seed)
        {
            // 真人閒置的微動以慢漂移為主, 頻率越高越小 (0-1 / 1-2 / 2-4 Hz 約 16 : 7 : 4.4);
            // 原本四個頻率 (0.5~3.7 Hz) 幅度差不多, 等幅的快速晃動看起來像手抖
            return 0.50f * Mathf.Sin(t * 1.3f + seed * 12.9898f)
                 + 0.30f * Mathf.Sin(t * 2.9f + seed * 78.233f)
                 + 0.14f * Mathf.Sin(t * 6.1f + seed * 37.719f)
                 + 0.06f * Mathf.Sin(t * 11.3f + seed * 93.1f);
        }

        public static float HandPosNoise(float t, float seed)
        {
            // 真人閒置的微動以慢漂移為主, 頻率越高越小 (0-1 / 1-2 / 2-4 Hz 約 16 : 7 : 4.4);
            // 原本四個頻率 (0.5~3.7 Hz) 幅度差不多, 等幅的快速晃動看起來像手抖
            return 0.50f * Mathf.Sin(t * 1.1f + seed * 12.9898f)
                 + 0.30f * Mathf.Sin(t * 2.5f + seed * 78.233f)
                 + 0.14f * Mathf.Sin(t * 5.3f + seed * 37.719f)
                 + 0.06f * Mathf.Sin(t * 11.1f + seed * 93.1f);
        }

        // Cardinal resting poses (+10 degrees larger swing)
        public static readonly Quaternion PoseUp = Quaternion.Euler(-90f, 0f, 0f);
        public static readonly Quaternion PoseDown = Quaternion.Euler(90f, 0f, 0f);
        public static readonly Quaternion PoseLeft = Quaternion.Euler(0f, -90f, 0f);
        public static readonly Quaternion PoseRight = Quaternion.Euler(0f, 90f, 0f);

        // Diagonal resting poses (+10 degrees)
        public static readonly Quaternion PoseUpLeft = Quaternion.Euler(-70f, -70f, 0f);
        public static readonly Quaternion PoseUpRight = Quaternion.Euler(-70f, 70f, 0f);
        public static readonly Quaternion PoseDownLeft = Quaternion.Euler(70f, -70f, 0f);
        public static readonly Quaternion PoseDownRight = Quaternion.Euler(70f, 70f, 0f);

        public static float SmoothStep(float t)
        {
            t = Mathf.Clamp01(t);
            return t * t * (3f - 2f * t);
        }

        public static float GetCutAngle(NoteData note)
        {
            float baseAngle = 180f;
            switch (note.cutDirection)
            {
                case NoteCutDirection.Up: baseAngle = 0f; break;
                case NoteCutDirection.Down: baseAngle = 180f; break;
                case NoteCutDirection.Left: baseAngle = 270f; break;
                case NoteCutDirection.Right: baseAngle = 90f; break;
                case NoteCutDirection.UpLeft: baseAngle = 315f; break;
                case NoteCutDirection.UpRight: baseAngle = 45f; break;
                case NoteCutDirection.DownLeft: baseAngle = 225f; break;
                case NoteCutDirection.DownRight: baseAngle = 135f; break;
                case NoteCutDirection.Any:
                case NoteCutDirection.None:
                default:
                    baseAngle = 180f;
                    break;
            }
            // 這裡的角度是順時針 (0=上 90=右), 遊戲的 cutDirectionAngleOffset 是逆時針為正, 所以要減.
            // (原本寫成加: 斜向疊塊被遊戲轉到沿連線方向時 (例如 18°), 揮刀方向反而偏了兩倍 (36°);
            //  對照遊戲內外生成的同一張譜確認)
            float a = (baseAngle - note.cutDirectionAngleOffset) % 360f;
            return a < 0f ? a + 360f : a;
        }

        /// <summary>
        /// Noodle Extensions 的方塊座標 (customData.coordinates / v2 的 _position, [x, y]: x = 軌道 - 2, y = 層, 可以是小數).
        /// 有的譜 (例如 Great Asset) 用它把方塊排到格子外, 或排成一條長條要慢慢拖過去; 原始的 lineIndex 那時只是佔位.
        /// 用參考比對 (同一個 NoteData 物件); 生成前由呼叫端填好, 左手映象的複本要另外放 (x -> -x - 1)
        /// </summary>
        public static readonly Dictionary<NoteData, Vector2> NoteCoords = new Dictionary<NoteData, Vector2>(new RefEq());
        internal sealed class RefEq : IEqualityComparer<NoteData>
        {
            public bool Equals(NoteData a, NoteData b) => ReferenceEquals(a, b);
            public int GetHashCode(NoteData n) => System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(n);
        }

        /// <summary>方塊在格子上的位置 (軌道, 層), 有 Noodle 座標時用座標, Mapping Extensions 的精確座標換算成格子</summary>
        public static Vector2 NoteGrid(NoteData note) =>
            NoteCoords.Count > 0 && NoteCoords.TryGetValue(note, out var c) ? new Vector2(c.x + 2f, c.y) : new Vector2(MePos(note.lineIndex), MePos((int)note.noteLineLayer));

        /// <summary>
        /// Mapping Extensions 的精確座標: lineIndex / lineLayer 的絕對值 >= 1000 時是 千分之一格, 1000 = 第 0 格, 2000 = 第 1 格, -1000 = 第 0 格, -2000 = 第 -1 格.
        /// (Appupupuepue E+ 整張都是 1000 / 4000 這種; 沒換算會當成幾百公尺外, 機器人整張空揮)
        /// </summary>
        public static float MePos(int v) => v >= 1000 ? v / 1000f - 1f : v <= -1000 ? v / 1000f + 1f : v;

        public static Vector3 GetNotePos(NoteData note)
        {
            Vector2 g = NoteGrid(note);
            float noteX = (g.x - 1.5f) * 0.60f;
            float noteY = 0.72f + g.y * 0.53f + NoteYOffset + NoteYAdjust; // 身高 1.50 時 Layer 0: 0.72, 1: 1.25, 2: 1.78
            return new Vector3(noteX, noteY, CutDistanceZ);
        }

        public static Vector3 RodriguesRotate(Vector3 v, Vector3 axis, float deg)
        {
            float rad = deg * Mathf.Deg2Rad;
            float c = Mathf.Cos(rad);
            float s = Mathf.Sin(rad);
            return (v * c + Vector3.Cross(axis, v) * s + axis * Vector3.Dot(axis, v) * (1f - c)).normalized;
        }

        public static (Quaternion start, Quaternion hit, Quaternion end) GetSwingPoses(NoteData note, NoteData prevNote, Vector3 wristPos, Quaternion currentRest)
        {
            Vector3 notePos = GetNotePos(note);
            Vector3 vCenter = (notePos - wristPos).normalized;

            Vector3 restFwd = currentRest * Vector3.forward;

            // Determine 2D cut direction
            Vector3 dCut = Vector3.down; // Default down
            switch (note.cutDirection)
            {
                case NoteCutDirection.Down: dCut = Vector3.down; break;
                case NoteCutDirection.Up: dCut = Vector3.up; break;
                case NoteCutDirection.Left: dCut = Vector3.left; break;
                case NoteCutDirection.Right: dCut = Vector3.right; break;
                case NoteCutDirection.UpLeft: dCut = new Vector3(-0.7071f, 0.7071f, 0f); break;
                case NoteCutDirection.UpRight: dCut = new Vector3(0.7071f, 0.7071f, 0f); break;
                case NoteCutDirection.DownLeft: dCut = new Vector3(-0.7071f, -0.7071f, 0f); break;
                case NoteCutDirection.DownRight: dCut = new Vector3(0.7071f, -0.7071f, 0f); break;
                case NoteCutDirection.Any:
                case NoteCutDirection.None:
                default:
                    // If following a note, inherit direction or natural flow
                    if (prevNote != null)
                    {
                        if (prevNote.cutDirection == NoteCutDirection.Up || prevNote.cutDirection == NoteCutDirection.UpLeft || prevNote.cutDirection == NoteCutDirection.UpRight)
                            dCut = Vector3.up;
                        else if (prevNote.cutDirection == NoteCutDirection.Down || prevNote.cutDirection == NoteCutDirection.DownLeft || prevNote.cutDirection == NoteCutDirection.DownRight)
                            dCut = Vector3.down;
                        else if (prevNote.cutDirection == NoteCutDirection.Left)
                            dCut = Vector3.left;
                        else if (prevNote.cutDirection == NoteCutDirection.Right)
                            dCut = Vector3.right;
                        else
                            dCut = (restFwd.y < -0.2f) ? Vector3.up : Vector3.down;
                    }
                    else
                    {
                        dCut = (restFwd.y < -0.2f) ? Vector3.up : Vector3.down;
                    }
                    break;
            }

            // Swing axis is perpendicular to line-of-sight and cut direction
            Vector3 swingAxis = Vector3.Cross(vCenter, dCut).normalized;
            if (swingAxis.sqrMagnitude < 0.01f)
            {
                swingAxis = Vector3.Cross(vCenter, Vector3.up).normalized;
            }

            // Pre-swing (-105 deg) and post-swing (+65 deg) directly in the cutting plane!
            Vector3 dPre = RodriguesRotate(vCenter, swingAxis, -105f);
            Vector3 dPost = RodriguesRotate(vCenter, swingAxis, 65f);

            Quaternion qStart = Quaternion.LookRotation(dPre, Vector3.up);
            Quaternion qHit = Quaternion.LookRotation(vCenter, Vector3.up);
            Quaternion qEnd = Quaternion.LookRotation(dPost, Vector3.up);

            return (qStart, qHit, qEnd);
        }

        public static Quaternion GetSafeBombPose(float tStart, float tEnd, List<NoteData> bombs, bool isLeft, Quaternion defaultRest)
        {
            if (bombs == null || bombs.Count == 0) return defaultRest;

            bool hasTopBomb = false;
            bool hasBottomBomb = false;

            for (int i = 0; i < bombs.Count; i++)
            {
                var b = bombs[i];
                if (b.time >= tStart - 0.25f && b.time <= tEnd + 0.15f)
                {
                    Vector2 bg = NoteGrid(b);
                    bool onHandSide = isLeft ? (bg.x <= 1.5f) : (bg.x >= 1.5f);
                    if (onHandSide)
                    {
                        if (bg.y >= 1.5f)
                        {
                            hasTopBomb = true;
                        }
                        else if (bg.y <= 0.5f)
                        {
                            hasBottomBomb = true;
                        }
                        else
                        {
                            hasTopBomb = true;
                        }
                    }
                }
            }

            // Both above and below -> horizontal middle between both!
            if (hasTopBomb && hasBottomBomb)
            {
                return Quaternion.Euler(0f, isLeft ? 10f : -10f, 0f);
            }
            // Bomb above -> diagonal down
            if (hasTopBomb)
            {
                return isLeft ? PoseDownLeft : PoseDownRight;
            }
            // Bomb below -> diagonal up
            if (hasBottomBomb)
            {
                return isLeft ? PoseUpLeft : PoseUpRight;
            }

            return defaultRest;
        }

#if !BOTPLAY_STANDALONE  // 遊戲外的工具 (tools/ApModelTool) 沒有 BeatLeader / 遊戲的修飾符型別
        // 修飾符程式碼必須和 BeatLeader 的解析一致 (MapEnhancer 寫入 / ReplayDataUtils.GetModifiersFromReplay 讀取):
        //   SS=慢速  FS=快速  SF=超快  SA=嚴格角度  SC=小方塊  CS=劍碰撞失敗  NA=無箭頭  NB=無炸彈  NO=無牆
        //   DA=消失箭頭  GN=幽靈音符  PM=專業模式  NF=0能量不失敗  IF=一擊即死  BE=電池能量
        public static string EncodeModifiers(GameplayModifiers m)
        {
            if (m == null) return "";
            var list = new List<string>();
            if (m.energyType == GameplayModifiers.EnergyType.Battery) list.Add("BE");
            if (m.noFailOn0Energy) list.Add("NF");
            if (m.instaFail) list.Add("IF");
            if (m.failOnSaberClash) list.Add("CS");
            if (m.smallCubes) list.Add("SC");
            if (m.enabledObstacleType == GameplayModifiers.EnabledObstacleType.NoObstacles) list.Add("NO");
            if (m.noBombs) list.Add("NB");
            if (m.songSpeed == GameplayModifiers.SongSpeed.Slower) list.Add("SS");
            else if (m.songSpeed == GameplayModifiers.SongSpeed.Faster) list.Add("FS");
            else if (m.songSpeed == GameplayModifiers.SongSpeed.SuperFast) list.Add("SF");
            if (m.disappearingArrows) list.Add("DA");
            if (m.ghostNotes) list.Add("GN");
            if (m.noArrows) list.Add("NA");
            if (m.proMode) list.Add("PM");
            if (m.strictAngles) list.Add("SA");
            return string.Join(",", list);
        }

        public static BLVector3 ToBLVector(Vector3 v)
        {
            return new BLVector3(v.x, v.y, v.z);
        }

        public static BLQuaternion ToBLQuaternion(Quaternion q)
        {
            return new BLQuaternion(q.x, q.y, q.z, q.w);
        }
#endif
    }
}



