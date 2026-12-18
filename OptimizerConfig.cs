using System.ComponentModel;
using Terraria.ModLoader.Config;

namespace ModpackOptimizer
{
    public class OptimizerConfig : ModConfig
    {
        public override ConfigScope Mode => ConfigScope.ClientSide;

        public static OptimizerConfig Instance { get; private set; }

        public override void OnLoaded()
        {
            Instance = this;
        }

        internal static void ClearInstance()
        {
            Instance = null;
        }

        [Header("RenderingAndLighting")]
        [DefaultValue(true)]
        public bool EnableOffscreenLightingCulling { get; set; } = true;

        [DefaultValue(true)]
        public bool EnableOffscreenDustCulling { get; set; } = true;

        [Range(400, 6000)]
        [Increment(200)]
        [DefaultValue(1200)]
        public int DustSoftCap { get; set; } = 1200;

        [DefaultValue(true)]
        public bool EnableOffscreenGoreCulling { get; set; } = true;

        [Header("CPUAndMemory")]
        [DefaultValue(true)]
        public bool EnableSmartGCPacing { get; set; } = true;

        [DefaultValue(true)]
        public bool BoostMainThreadPriority { get; set; } = true;

        [DefaultValue(true)]
        public bool ForceMultiCoreLightBlur { get; set; } = true;

        [Range(20, 100)]
        [Increment(10)]
        [DefaultValue(50)]
        public int CombatTextSoftCap { get; set; } = 50;

        [Header("MultiCoreAndModpack")]
        [DefaultValue(true)]
        public bool EnablePersistentParallelPool { get; set; } = true;

        [DefaultValue(true)]
        public bool EnableWorkStealingParallel { get; set; } = true;

        [DefaultValue(false)]
        public bool EnableRenderTargetThrottling { get; set; } = false;

        [DefaultValue(true)]
        public bool EnablePartialFrameRenderCaching { get; set; } = true;

        [DefaultValue(true)]
        public bool EnableZeroAllocEngineHooks { get; set; } = true;

        [DefaultValue(true)]
        public bool EnableChatTextOptimization { get; set; } = true;

        [DefaultValue(true)]
        public bool EnableCalamityRenderFix { get; set; } = true;

        [Range(0, 20)]
        [Increment(1)]
        [DefaultValue(3)]
        public int MaxMiracleBlightShaderDraws { get; set; } = 3;

        [DefaultValue(true)]
        public bool EnableModpackMicroFixes { get; set; } = true;

        [Header("Diagnostics")]
        [DefaultValue(false)]
        public bool ShowOptimizerHUD { get; set; } = false;

        [ReloadRequired]
        [DefaultValue(false)]
        public bool LogPerfToClientLog { get; set; } = false;

        [ReloadRequired]
        [DefaultValue(false)]
        public bool EnableDeepPerModProfiling { get; set; } = false;
    }
}
