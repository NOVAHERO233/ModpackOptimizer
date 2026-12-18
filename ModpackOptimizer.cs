using Terraria.ModLoader;

namespace ModpackOptimizer
{
    public class ModpackOptimizer : Mod
    {
        public static ModKeybind ToggleHudKeybind { get; private set; }

        public override void Load()
        {
            if (!Terraria.Main.dedServ)
                ToggleHudKeybind = KeybindLoader.RegisterKeybind(this, "TogglePerformanceHUD", "F8");
        }

        public override void Unload()
        {
            ToggleHudKeybind = null;
            OptimizerConfig.ClearInstance();
        }
    }
}
