using System.Runtime.CompilerServices;
using Unity.Burst;
using Unity.Mathematics;

namespace MajdataViewX.Notes
{
    /// <summary>
    /// touch / touch-hold 的流速模型（UI 1.0~10.0，0.25 一档）。
    /// <para>时长：<c>DefaultMsec = 240000 / OptionTouch</c> 毫秒；本工程 100px/单位，
    /// touch 与 touch-hold 共用 0.34 单位（34px）行程和同一 <c>DefaultMsec</c>，
    /// 因此两者的像素速度相同。</para>
    /// <para>位置：四次缓动 <c>fanDist = FanTravel × (1 − E(x))</c>；扇片先在最大距离淡入 20%，
    /// 再用 80% 的时长收拢。</para>
    /// <para>收拢终点：touch 从静止偏移 0.16 收到 <c>fanDist = 0.066</c>（中心 0.226）；
    /// touch-hold 从 0.226 收到 <c>fanDist = 0</c>（中心同为 0.226），
    /// 两者尖端都停在距判定中心约 0.6px 处。</para>
    /// </summary>
    [BurstCompile]
    public static class TouchSpeed
    {
        /// <summary>touch / touch-hold 共用的扇片行程（单位）：34px。</summary>
        public const float FanTravel = 0.34f;

        /// <summary>
        /// 标准扇片行程（单位），当前与 <see cref="FanTravel"/> 相同。
        /// 单独保留用于按行程比例换算时长；以后改 FanTravel 时不会速度失配。
        /// </summary>
        public const float StandardTravel = 0.34f;

        /// <summary>三角尖端到扇片精灵中心的距离（单位，约 22px）。</summary>
        public const float TipDistance = 0.22f;

        /// <summary>touch 的静止偏移基准（单位）：扇片中心 = 0.16 + fanDist。</summary>
        public const float TouchFanRestOffset = 0.16f;

        /// <summary>touch-hold 的静止偏移基准（单位）：扇片中心 = 0.226 + fanDist。</summary>
        public const float TouchHoldFanRestOffset = 0.226f;

        /// <summary>
        /// touch 的收拢停止距离（单位）：0.066。<c>0.16 + 0.066 = 0.226</c>，
        /// 扇片中心停在 0.226，尖端距判定中心约 0.6px。
        /// </summary>
        public const float TouchFanStopDistance = 0.066f;

        /// <summary>
        /// touch-hold 的收拢停止距离（单位）：0，即收到 <c>fanDist = 0</c> 为止。
        /// 扇片中心停在 0.226，尖端距判定中心约 0.6px。
        /// </summary>
        public const float TouchHoldFanStopDistance = 0f;

        /// <summary>UI → OptionTouch 查表：超出 [1, 10] 截断，按 0.25 吸附。</summary>
        public static float OptionFromUi(float ui)
        {
            var index = (int)math.round(math.clamp(ui, 1f, 10f) * 4f) - 4;
            if (index < 0) index = 0;
            else if (index > 36) index = 36;

            // UI ≥ 5.0（index ≥ 14）为等差段：OptionTouch = 25 × index（350..900）
            if (index >= 14)
                return index * 25f;

            switch (index)
            {
                case 0: return 175f;
                case 1: return 183f;
                case 2: return 200f;
                case 3: return 212f;
                case 4: return 225f;
                case 5: return 237f;
                case 6: return 250f;
                case 7: return 262f;
                case 8: return 275f;
                case 9: return 283f;
                case 10: return 300f;
                case 11: return 312f;
                case 12: return 325f;
                default: return 337f; // index 13
            }
        }

        /// <summary>
        /// touch / touch-hold 的时长：<c>move = FanTravel / 标准行程 × DefaultMsec</c>
        /// （当前 240 / OptionTouch 秒）。
        /// 每帧调用，播放中修改 TouchSpeed 立即生效；保持 20% 淡入 / 80% 收拢的节奏。
        /// </summary>
        public static void GetDurations(float ui, out float whole, out float move, out float display)
        {
            var option = OptionFromUi(ui);
            move = FanTravel * (240f / option) / StandardTravel;
            whole = move / 0.8f;
            display = 0.2f * whole;
        }
    }

    /// <summary>touch / touch-hold 扇片的四次缓动（Burst 兼容）。</summary>
    [BurstCompile]
    public static class TouchMotion
    {
        /// <summary>
        /// 四次缓动 <c>E(x) = 3.5x⁴ − 3.75x³ + 1.45x² − 0.05x + 0.0005</c>。
        /// <paramref name="timing"/> 为距命中时间（判定前为负），<paramref name="moveDuration"/> 为收拢时长，
        /// <paramref name="stopDistance"/> 为停止距离。
        /// x = 1 处 E 约为 1.15，会越过 0；这里按停止距离截断，避免扇片穿过判定中心。
        /// </summary>
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static float FanDistance(float timing, float moveDuration, float stopDistance)
        {
            var x = math.saturate(1f + timing / moveDuration);
            var eased = 3.5f * x * x * x * x - 3.75f * x * x * x + 1.45f * x * x - 0.05f * x + 0.0005f;
            return math.clamp(TouchSpeed.FanTravel * (1f - eased), stopDistance, TouchSpeed.FanTravel);
        }
    }
}
