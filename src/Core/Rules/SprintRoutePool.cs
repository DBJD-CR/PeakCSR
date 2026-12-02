using System;

namespace PeakCSR
{
    // 单群系冲刺的随机取路池: 唯一事实源
    //
    // route 4 (火山槽位, 含雾沼/城塞变体) 没有"点亮即完赛"的出口篝火
    // 而天阶 8 的顶峰被 Ascents.shouldRequireNadir 强制拦下, 唯一出口是走天底;
    // 进天底又必须先集齐前 4 个群系雕像上的护符换到信物。
    // 单群系局只加载 1 个群系, 护符永远凑不齐 -> 双方都被锁死在对局里。
    //
    // 因此天阶 8 时把 route 4 从取路池里剔除。route 1/2/3 有出口篝火, 完全不受影响。
    public static class SprintRoutePool
    {
        // 仍拥有出口篝火 (点亮即完赛) 的最大路线号
        public const int LastCampfireEndingRoute = 3;

        // 达到该天阶后顶峰不再召唤直升机, 只能走天底
        public const int NadirRequiredAscent = 8;

        // 收窄后的 rng.Next 上界 (exclusive)
        // exclusiveUpper 与 game 的 SprintBiomeCount() 同义: 可用路线号是 1 .. exclusiveUpper-1
        public static int EffectiveUpperBound(int ascent, int exclusiveUpper)
        {
            int upper = exclusiveUpper < 2 ? 2 : exclusiveUpper;
            if (ascent >= NadirRequiredAscent && upper > LastCampfireEndingRoute + 1)
            {
                upper = LastCampfireEndingRoute + 1;
            }
            return upper;
        }

        // 在池子里等概率取一条路线; rng 由调用方注入, 保证建房/重掷/练习三处同源
        public static int Roll(int ascent, int exclusiveUpper, Random rng)
        {
            int upper = EffectiveUpperBound(ascent, exclusiveUpper);
            return rng.Next(1, upper);
        }
    }
}
