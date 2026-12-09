using System.ComponentModel;
using Terraria.ModLoader.Config;

namespace ModpackOptimizer
{
    public class ServerOptimizerConfig : ModConfig
    {
        public override ConfigScope Mode => ConfigScope.ServerSide;

        public static ServerOptimizerConfig Instance { get; private set; }

        public override void OnLoaded()
        {
            Instance = this;
        }

        [Header("MultiplayerNetwork")]
        [DefaultValue(true)]
        public bool EnableProjectileSyncOptimization { get; set; } = true;

        [Range(2400, 12000)]
        [Increment(400)]
        [DefaultValue(4800)]
        public int ProjectileSyncRadiusPx { get; set; } = 4800;

        [Range(1, 10)]
        [Increment(1)]
        [DefaultValue(2)]
        public int MinProjectileUpdateIntervalTicks { get; set; } = 2;

        [DefaultValue(true)]
        public bool EnableNpcSyncOptimization { get; set; } = true;

        [Range(2400, 14000)]
        [Increment(400)]
        [DefaultValue(5600)]
        public int NpcSyncRadiusPx { get; set; } = 5600;

        [Range(1, 10)]
        [Increment(1)]
        [DefaultValue(3)]
        public int WormSegmentSyncIntervalTicks { get; set; } = 3;

        [DefaultValue(true)]
        public bool EnableTileEntitySyncThrottle { get; set; } = true;

        [Range(1, 60)]
        [Increment(5)]
        [DefaultValue(10)]
        public int TileEntityMinIntervalTicks { get; set; } = 10;

        [Header("ServerCPU")]
        [DefaultValue(true)]
        public bool EnableServerTickStability { get; set; } = true;
    }
}
