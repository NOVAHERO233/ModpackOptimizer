using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Text;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.DataStructures;
using Terraria.Graphics;
using Terraria.Graphics.Effects;
using Terraria.ModLoader;
using Terraria.UI;

namespace ModpackOptimizer.Systems
{
    /// <summary>
    /// Low-overhead exclusive-time per-stage Update/Draw/GC allocation profiler.
    /// Uses stack-based stage push/pop so nested hooks never double-count.
    /// </summary>
    public class FrameProfilerSystem : ModSystem
    {
        private enum DrawStage
        {
            None = -1,
            Monoliths = 0,
            RenderTargets = 1, // RenderWalls/RenderBackground/RenderWater
            Tiles = 2,
            Walls = 3,
            BackgroundAndLight = 4, // DrawBackground/DrawBackgroundBlackFill/DrawBlack/DrawWaters
            Players = 5,
            NPCs = 6,
            Projectiles = 7,
            DustAndMisc = 8, // DrawDust/DrawGore/DrawItems
            PostFX = 9,      // FilterManager.EndCapture
            UI = 10,
            EnsureRT = 11,
            RenderTiles = 12,
            CachedProjs = 13,
            PostDrawTiles = 14,
            PostDrawIntf = 15,
            RenderBG = 16,
            RenderWater = 17,
            Lighting = 18,
            DrawMap = 19,
            DrawSkyBG = 20,
            Overlays = 21,
            CachedNPCs = 22,
            Rain = 23,
            Wires = 24,
            PlayerChat = 25,
            Count = 26
        }

        private static readonly Stopwatch _updSw = new Stopwatch();
        private static readonly double MsPerTick = 1000.0 / Stopwatch.Frequency;

        private static bool _worldUpdateExecuted;

        // Accumulators within a single Update tick
        private static double _tickPlrMs;
        private static double _tickNpcMs;
        private static double _tickProjMs;
        private static double _tickDustMs;
        private static double _tickSysMs;

        // Smoothed Update stage ms
        public static double SmoothedPlrMs { get; private set; }
        public static double SmoothedNpcMs { get; private set; }
        public static double SmoothedProjMs { get; private set; }
        public static double SmoothedDustMs { get; private set; }
        public static double SmoothedSysMs { get; private set; }

        // Exclusive Draw stage timing state
        private static readonly double[] _frameStageMs = new double[(int)DrawStage.Count];
        private static DrawStage _activeStage = DrawStage.None;
        private static long _activeStageStartTs;

        // Smoothed Draw stage ms
        public static double SmoothedDrawMonolithsMs { get; private set; }
        public static double SmoothedDrawRenderTargetsMs { get; private set; }
        public static double SmoothedDrawEnsureRtMs { get; private set; }
        public static double SmoothedDrawRenderTilesMs { get; private set; }
        public static double SmoothedDrawWbwRtMs { get; private set; }
        public static double SmoothedDrawRenderBgRtMs { get; private set; }
        public static double SmoothedDrawRenderWaterRtMs { get; private set; }
        public static double SmoothedDrawTilesMs { get; private set; }
        public static double SmoothedDrawWallsMs { get; private set; }
        public static double SmoothedDrawBgMs { get; private set; }
        public static double SmoothedDrawPlayersMs { get; private set; }
        public static double SmoothedDrawNpcMs { get; private set; }
        public static double SmoothedDrawProjMs { get; private set; }
        public static double SmoothedDrawDustMs { get; private set; }
        public static double SmoothedPostFxMs { get; private set; }
        public static double SmoothedUiMs { get; private set; }
        public static double SmoothedCachedProjsMs { get; private set; }
        public static double SmoothedPostDrawTilesMs { get; private set; }
        public static double SmoothedPostDrawIntfMs { get; private set; }
        public static double SmoothedDrawLightingMs { get; private set; }
        public static double SmoothedDrawMapMs { get; private set; }
        public static double SmoothedDrawSkyBgMs { get; private set; }
        public static double SmoothedDrawOverlaysMs { get; private set; }
        public static double SmoothedDrawCachedNpcsMs { get; private set; }
        public static double SmoothedDrawRainMs { get; private set; }
        public static double SmoothedDrawWiresMs { get; private set; }
        public static double SmoothedDrawChatMs { get; private set; }
        public static double SmoothedDrawOtherMs { get; private set; }

        // Per-Mod / Per-Class hotspot tracking (Update, Player, System, PostDrawTiles, UI)
        private static string[] _modNames = Array.Empty<string>();
        private static short[] _projModIdx = Array.Empty<short>();
        private static short[] _npcModIdx = Array.Empty<short>();
        private static long[] _projTicksByMod = Array.Empty<long>();
        private static long[] _npcTicksByMod = Array.Empty<long>();
        private static long[] _ptilTicksByMod = Array.Empty<long>();
        private static string[] _plrNames = Array.Empty<string>();
        private static string[] _plrDrwNames = Array.Empty<string>();
        private static long[] _plrUpdTicks = Array.Empty<long>();
        private static long[] _plrDrwTicks = Array.Empty<long>();
        private static string[] _drwLayerNames = Array.Empty<string>();
        private static long[] _drwLayerTicks = Array.Empty<long>();
        private static string[] _sysNames = Array.Empty<string>();
        private static long[] _sysUpdTicks = Array.Empty<long>();
        private static readonly Dictionary<ModSystem, short> _sysToModIdx = new Dictionary<ModSystem, short>(128);
        private static readonly Dictionary<ModSystem, short> _sysToSysIdx = new Dictionary<ModSystem, short>(256);
        private static readonly Dictionary<PlayerDrawLayer, short> _drwLayerToIdx = new Dictionary<PlayerDrawLayer, short>(128);
        private static readonly Dictionary<string, long> _uiTicksByLayer = new Dictionary<string, long>(64, StringComparer.Ordinal);
        private static int _ticksInWindow;
        private static int _drawFramesInWindow;
        private static long _uiLayerSumTicks;
        private static double _tickNetMs;
        private static double _tickPreEntMs;
        private static double _tickWorldGenMs;
        private static double _tickUpdTimeMs;
        private static double _tickUiUpdMs;
        private static int _netPktsInWindow;
        public static double SmoothedNetMs { get; private set; }
        public static double SmoothedPreEntMs { get; private set; }
        public static double SmoothedWorldGenMs { get; private set; }
        public static double SmoothedUpdTimeMs { get; private set; }
        public static double SmoothedUiUpdMs { get; private set; }
        private static long _lastCulledDusts;
        private static long _lastCulledLights;
        private static readonly StringBuilder _topSb = new StringBuilder(256);
        private static bool _shouldProfileCached;
        private static bool _heavyDetoursInstalled;

        // GC & Allocation Rate (Main Thread)
        private static long _lastAllocBytes;
        private static long _lastAllocTimestamp;
        private static int _lastGen0;
        private static int _lastGen1;
        private static int _lastGen2;
        private static long _lastLogTimestamp;

        public static double MainThreadAllocMbPerSec { get; private set; }
        public static int Gen0Delta10s { get; private set; }
        public static int Gen1Delta10s { get; private set; }
        public static int Gen2Delta10s { get; private set; }

        internal static bool ShouldProfile => _shouldProfileCached;

        internal static void RefreshShouldProfile()
        {
            if (Main.gameMenu || Main.dedServ)
            {
                _shouldProfileCached = false;
                return;
            }
            OptimizerConfig cfg = OptimizerConfig.Instance ?? ModContent.GetInstance<OptimizerConfig>();
            _shouldProfileCached = OptimizerHUDSystem.IsHudCurrentlyVisible || (cfg?.LogPerfToClientLog ?? false);
        }

        internal static void ClearWorldUpdateExecuted()
        {
            _worldUpdateExecuted = false;
        }

        internal static bool ConsumeWorldUpdateExecuted()
        {
            bool ran = _worldUpdateExecuted;
            _worldUpdateExecuted = false;
            return ran;
        }

        internal static void BeginDrawFrame()
        {
            RefreshShouldProfile();
            Array.Clear(_frameStageMs, 0, _frameStageMs.Length);
            _activeStage = DrawStage.None;
            _activeStageStartTs = 0;
        }

        public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

        public override void Load()
        {
            if (Main.dedServ)
                return;

            long now = Stopwatch.GetTimestamp();
            _lastAllocTimestamp = now;
            _lastLogTimestamp = now;
            _lastAllocBytes = GC.GetAllocatedBytesForCurrentThread();
            _lastGen0 = GC.CollectionCount(0);
            _lastGen1 = GC.CollectionCount(1);
            _lastGen2 = GC.CollectionCount(2);

            OptimizerConfig cfg = OptimizerConfig.Instance ?? ModContent.GetInstance<OptimizerConfig>();
            bool enableHeavyProfiler = cfg != null && (cfg.LogPerfToClientLog || cfg.EnableDeepPerModProfiling);
            _heavyDetoursInstalled = enableHeavyProfiler;
            if (!enableHeavyProfiler)
                return;

            On_Main.CheckMonoliths += HookCheckMonoliths;
            On_Main.EnsureRenderTargetContent += HookEnsureRenderTargets;
            On_Main.RenderTiles += HookRenderTiles;
            On_Main.RenderTiles2 += HookRenderTiles2;
            On_Main.RenderWalls += HookRenderWalls;
            On_Main.RenderBackground += HookRenderBackground;
            On_Main.RenderWater += HookRenderWater;
            On_Main.DoDraw_Tiles_Solid += HookTilesSolid;
            On_Main.DoDraw_WallsAndBlacks += HookWallsAndBlacks;
            On_Main.DrawBackground += HookDrawBackground;
            On_Main.DrawBackgroundBlackFill += HookDrawBackgroundBlackFill;
            On_Main.DrawBlack += HookDrawBlack;
            On_Main.DrawWaters += HookDrawWaters;
            On_Main.DrawPlayers_BehindNPCs += HookDrawPlayersBehind;
            On_Main.DrawPlayers_AfterProjectiles += HookDrawPlayersAfter;
            On_Main.DrawNPCs += HookDrawNPCs;
            On_Main.DrawProjectiles += HookDrawProjectiles;
            On_Main.DrawDust += HookDrawDust;
            On_Main.DrawGore += HookDrawGore;
            On_Main.DrawItems += HookDrawItems;
            On_Main.DrawCachedProjs += HookDrawCachedProjs;
            On_Main.DoLightTiles += HookDoLightTiles;
            On_Main.DrawToMap += HookDrawToMap;
            On_Main.DrawToMap_Section += HookDrawToMapSection;
            On_Main.DrawBG += HookDrawBG;
            On_Main.DrawStarsInBackground += HookDrawStarsInBackground;
            On_Main.DrawSunAndMoon += HookDrawSunAndMoon;
            On_Main.DrawCachedNPCs += HookDrawCachedNPCs;
            On_Main.DrawRain += HookDrawRain;
            On_Main.DrawWires += HookDrawWires;
            On_Main.DrawPlayerChatBubbles += HookDrawPlayerChatBubbles;
            On_FilterManager.EndCapture += HookEndCapture;
            On_Main.DrawInterface += HookDrawInterface;
            On_Projectile.Update += HookProjectileUpdate;
            On_NPC.UpdateNPC += HookNpcUpdate;
            On_Netplay.UpdateInMainThread += HookNetplayUpdate;
            On_MessageBuffer.GetData += HookMessageBufferGetData;
            On_WorldGen.UpdateWorld += HookUpdateWorld;
            On_Main.UpdateTime += HookUpdateTime;
            On_Main.UpdateUIStates += HookUpdateUIStates;

            MethodInfo overlayDraw = typeof(OverlayManager).GetMethod(
                "Draw",
                BindingFlags.Public | BindingFlags.Instance,
                null,
                new[] { typeof(SpriteBatch), typeof(RenderLayers), typeof(bool) },
                null);
            if (overlayDraw != null)
            {
                MonoModHooks.Add(overlayDraw, (OrigOverlayDraw orig, OverlayManager self, SpriteBatch sb, RenderLayers layer, bool beginSpriteBatch) =>
                {
                    if (!ShouldProfile || Main.dedServ) { orig(self, sb, layer, beginSpriteBatch); return; }
                    DrawStage prev = EnterStage(DrawStage.Overlays);
                    try { orig(self, sb, layer, beginSpriteBatch); } finally { ExitStage(prev); }
                });
            }

            MethodInfo preUpdEntities = typeof(SystemLoader).GetMethod("PreUpdateEntities", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
            if (preUpdEntities != null)
            {
                MonoModHooks.Add(preUpdEntities, (OrigSystemDrawVoid orig) =>
                {
                    if (!ShouldProfile || Main.dedServ) { orig(); return; }
                    long t0 = Stopwatch.GetTimestamp();
                    orig();
                    _tickPreEntMs += (Stopwatch.GetTimestamp() - t0) * MsPerTick;
                });
            }

            MethodInfo layerDraw = typeof(GameInterfaceLayer).GetMethod("Draw", BindingFlags.Public | BindingFlags.Instance);
            if (layerDraw != null)
            {
                MonoModHooks.Add(layerDraw, (OrigLayerDraw orig, GameInterfaceLayer self) =>
                {
                    if (!ShouldProfile || Main.dedServ)
                        return orig(self);
                    long t0 = Stopwatch.GetTimestamp();
                    bool res = orig(self);
                    long dt = Stopwatch.GetTimestamp() - t0;
                    _uiLayerSumTicks += dt;
                    string key = self.Name ?? "Unknown";
                    _uiTicksByLayer[key] = (_uiTicksByLayer.TryGetValue(key, out long prev) ? prev : 0L) + dt;
                    return res;
                });
            }

            TryHookSystemLoaderDraw(
                typeof(SystemLoader).GetMethod("PostDrawTiles", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static),
                DrawStage.PostDrawTiles);
            TryHookSystemLoaderDraw(
                typeof(SystemLoader).GetMethod("PostDrawInterface", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static),
                DrawStage.PostDrawIntf);
        }

        private delegate void OrigSystemDrawVoid();
        private delegate void OrigSystemDrawSb(SpriteBatch spriteBatch);
        private delegate void OrigModSystemVoid(ModSystem self);
        private delegate bool OrigLayerDraw(GameInterfaceLayer self);
        private delegate void OrigOverlayDraw(OverlayManager self, SpriteBatch sb, RenderLayers layer, bool beginSpriteBatch);
        private delegate void OrigModPlayerVoid(ModPlayer self);
        private delegate void OrigModPlayerRefFloat(ModPlayer self, ref float val);
        private delegate void OrigModPlayerRefDrawSet(ModPlayer self, ref PlayerDrawSet drawInfo);
        private delegate void OrigModPlayerDrawSet(ModPlayer self, PlayerDrawSet drawInfo);
        private delegate void OrigModPlayerDrawEffects(ModPlayer self, PlayerDrawSet drawInfo, ref float r, ref float g, ref float b, ref float a, ref bool fullBright);
        private delegate void OrigModPlayerDrawCamera(ModPlayer self, Camera camera);
        private delegate void OrigPlayerDrawLayerDraw(PlayerDrawLayer self, ref PlayerDrawSet drawInfo);

        private static void TryHookSystemLoaderDraw(MethodInfo method, DrawStage stage)
        {
            if (method == null)
                return;
            var p = method.GetParameters();
            if (p.Length == 0)
            {
                MonoModHooks.Add(method, (OrigSystemDrawVoid orig) =>
                {
                    if (!ShouldProfile) { orig(); return; }
                    DrawStage prev = EnterStage(stage);
                    try { orig(); } finally { ExitStage(prev); }
                });
            }
            else if (p.Length == 1 && p[0].ParameterType == typeof(SpriteBatch))
            {
                MonoModHooks.Add(method, (OrigSystemDrawSb orig, SpriteBatch sb) =>
                {
                    if (!ShouldProfile) { orig(sb); return; }
                    DrawStage prev = EnterStage(stage);
                    try { orig(sb); } finally { ExitStage(prev); }
                });
            }
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ || !_heavyDetoursInstalled)
                return;

            var mods = ModLoader.Mods;
            var names = new string[mods.Length + 1];
            names[0] = "Vanilla";
            var nameToIdx = new Dictionary<string, short>(mods.Length + 1, StringComparer.Ordinal);
            nameToIdx["Vanilla"] = 0;
            for (int i = 0; i < mods.Length; i++)
            {
                string n = mods[i].Name;
                names[i + 1] = n;
                nameToIdx[n] = (short)(i + 1);
            }

            short[] projMap = new short[ProjectileLoader.ProjectileCount];
            for (int t = 0; t < projMap.Length; t++)
            {
                ModProjectile mp = ProjectileLoader.GetProjectile(t);
                if (mp?.Mod != null && nameToIdx.TryGetValue(mp.Mod.Name, out short idx))
                    projMap[t] = idx;
            }

            short[] npcMap = new short[NPCLoader.NPCCount];
            for (int t = 0; t < npcMap.Length; t++)
            {
                ModNPC mn = NPCLoader.GetNPC(t);
                if (mn?.Mod != null && nameToIdx.TryGetValue(mn.Mod.Name, out short idx))
                    npcMap[t] = idx;
            }

            _modNames = names;
            _projModIdx = projMap;
            _npcModIdx = npcMap;
            _projTicksByMod = new long[names.Length];
            _npcTicksByMod = new long[names.Length];
            _ptilTicksByMod = new long[names.Length];

            _sysToModIdx.Clear();
            _sysToSysIdx.Clear();
            _drwLayerToIdx.Clear();

            var hookedPostDrawTiles = new HashSet<MethodInfo>();
            var hookedSysUpd = new HashSet<MethodInfo>();
            var sysList = new List<string>(256);
            string[] sysUpdMethodNames =
            {
                "PreUpdateEntities", "PreUpdatePlayers", "PostUpdatePlayers",
                "PreUpdateNPCs", "PostUpdateNPCs", "PreUpdateProjectiles", "PostUpdateProjectiles",
                "PreUpdateDusts", "PostUpdateDusts", "PreUpdateTime", "PostUpdateTime",
                "PreUpdateWorld", "PostUpdateWorld", "PostUpdateEverything"
            };

            const BindingFlags InstDecl = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            foreach (ModSystem sys in ModContent.GetContent<ModSystem>())
            {
                if (sys?.Mod != null && nameToIdx.TryGetValue(sys.Mod.Name, out short mIdx))
                {
                    _sysToModIdx[sys] = mIdx;
                    MethodInfo m = sys.GetType().GetMethod("PostDrawTiles", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                    if (m != null && !m.IsAbstract && hookedPostDrawTiles.Add(m))
                    {
                        MonoModHooks.Add(m, (OrigModSystemVoid orig, ModSystem self) =>
                        {
                            if (!ShouldProfile || Main.dedServ) { orig(self); return; }
                            long t0 = Stopwatch.GetTimestamp();
                            orig(self);
                            long dt = Stopwatch.GetTimestamp() - t0;
                            if (_sysToModIdx.TryGetValue(self, out short idx) && (uint)idx < (uint)_ptilTicksByMod.Length)
                                _ptilTicksByMod[idx] += dt;
                        });
                    }
                }

                if (sys == null || ReferenceEquals(sys, this))
                    continue;

                short sysIdx = (short)sysList.Count;
                sysList.Add((sys.Mod != null ? sys.Mod.Name : "Vanilla") + "." + sys.GetType().Name);
                _sysToSysIdx[sys] = sysIdx;
            }

            _sysNames = sysList.ToArray();
            _sysUpdTicks = new long[_sysNames.Length];

            bool deepPerMod = (OptimizerConfig.Instance ?? ModContent.GetInstance<OptimizerConfig>())?.EnableDeepPerModProfiling == true;
            if (!deepPerMod)
            {
                _plrNames = Array.Empty<string>();
                _plrDrwNames = Array.Empty<string>();
                _plrUpdTicks = Array.Empty<long>();
                _plrDrwTicks = Array.Empty<long>();
                _drwLayerNames = Array.Empty<string>();
                _drwLayerTicks = Array.Empty<long>();
                return;
            }

            foreach (ModSystem sys in ModContent.GetContent<ModSystem>())
            {
                if (sys == null || ReferenceEquals(sys, this))
                    continue;

                Type sysType = sys.GetType();
                for (int k = 0; k < sysUpdMethodNames.Length; k++)
                {
                    MethodInfo um = sysType.GetMethod(sysUpdMethodNames[k], InstDecl, null, Type.EmptyTypes, null);
                    if (um != null && !um.IsAbstract && hookedSysUpd.Add(um))
                    {
                        MonoModHooks.Add(um, (OrigModSystemVoid orig, ModSystem self) =>
                        {
                            if (!ShouldProfile || Main.dedServ) { orig(self); return; }
                            long t0 = Stopwatch.GetTimestamp();
                            orig(self);
                            long dt = Stopwatch.GetTimestamp() - t0;
                            if (_sysToSysIdx.TryGetValue(self, out short sIdx) && (uint)sIdx < (uint)_sysUpdTicks.Length)
                                _sysUpdTicks[sIdx] += dt;
                        });
                    }
                }
            }

            // ModPlayer update + draw attribution (indexed directly by ModPlayer.Index, 0 hash / 0 alloc)
            int plrCount = 0;
            foreach (ModPlayer mp in ModContent.GetContent<ModPlayer>())
            {
                if (mp != null && mp.Index + 1 > plrCount)
                    plrCount = mp.Index + 1;
            }
            _plrNames = new string[plrCount];
            _plrDrwNames = new string[plrCount];
            _plrUpdTicks = new long[plrCount];
            _plrDrwTicks = new long[plrCount];

            var hookedPlrMethods = new HashSet<MethodInfo>();
            string[] plrUpdVoidNames =
            {
                "ResetEffects", "PreUpdate", "PreUpdateBuffs", "PostUpdateBuffs",
                "UpdateEquips", "PostUpdateEquips", "PostUpdateMiscEffects",
                "PostUpdateRunSpeeds", "PreUpdateMovement", "PostUpdate",
                "UpdateDead", "UpdateBadLifeRegen", "UpdateLifeRegen", "FrameEffects"
            };

            foreach (ModPlayer mp in ModContent.GetContent<ModPlayer>())
            {
                if (mp == null)
                    continue;

                int idx = mp.Index;
                if ((uint)idx < (uint)plrCount)
                {
                    string modPart = mp.Mod != null ? mp.Mod.Name : "Vanilla";
                    string full = modPart + "." + mp.GetType().Name;
                    _plrNames[idx] = full;
                    _plrDrwNames[idx] = full + "(MP)";
                }

                Type mpType = mp.GetType();
                for (int k = 0; k < plrUpdVoidNames.Length; k++)
                {
                    MethodInfo pm = mpType.GetMethod(plrUpdVoidNames[k], InstDecl, null, Type.EmptyTypes, null);
                    if (pm != null && !pm.IsAbstract && hookedPlrMethods.Add(pm))
                    {
                        MonoModHooks.Add(pm, (OrigModPlayerVoid orig, ModPlayer self) =>
                        {
                            if (!ShouldProfile || Main.dedServ) { orig(self); return; }
                            long t0 = Stopwatch.GetTimestamp();
                            orig(self);
                            long dt = Stopwatch.GetTimestamp() - t0;
                            int pIdx = self.Index;
                            if ((uint)pIdx < (uint)_plrUpdTicks.Length)
                                _plrUpdTicks[pIdx] += dt;
                        });
                    }
                }

                MethodInfo natRegen = mpType.GetMethod("NaturalLifeRegen", InstDecl, null, new[] { typeof(float).MakeByRefType() }, null);
                if (natRegen != null && !natRegen.IsAbstract && hookedPlrMethods.Add(natRegen))
                {
                    MonoModHooks.Add(natRegen, (OrigModPlayerRefFloat orig, ModPlayer self, ref float regen) =>
                    {
                        if (!ShouldProfile || Main.dedServ) { orig(self, ref regen); return; }
                        long t0 = Stopwatch.GetTimestamp();
                        orig(self, ref regen);
                        long dt = Stopwatch.GetTimestamp() - t0;
                        int pIdx = self.Index;
                        if ((uint)pIdx < (uint)_plrUpdTicks.Length)
                            _plrUpdTicks[pIdx] += dt;
                    });
                }

                MethodInfo modDrawInfo = mpType.GetMethod("ModifyDrawInfo", InstDecl, null, new[] { typeof(PlayerDrawSet).MakeByRefType() }, null);
                if (modDrawInfo != null && !modDrawInfo.IsAbstract && hookedPlrMethods.Add(modDrawInfo))
                {
                    MonoModHooks.Add(modDrawInfo, (OrigModPlayerRefDrawSet orig, ModPlayer self, ref PlayerDrawSet drawInfo) =>
                    {
                        if (!ShouldProfile || Main.dedServ) { orig(self, ref drawInfo); return; }
                        long t0 = Stopwatch.GetTimestamp();
                        orig(self, ref drawInfo);
                        long dt = Stopwatch.GetTimestamp() - t0;
                        int pIdx = self.Index;
                        if ((uint)pIdx < (uint)_plrDrwTicks.Length)
                            _plrDrwTicks[pIdx] += dt;
                    });
                }

                MethodInfo drawFx = mpType.GetMethod("DrawEffects", InstDecl, null, new[]
                {
                    typeof(PlayerDrawSet),
                    typeof(float).MakeByRefType(),
                    typeof(float).MakeByRefType(),
                    typeof(float).MakeByRefType(),
                    typeof(float).MakeByRefType(),
                    typeof(bool).MakeByRefType()
                }, null);
                if (drawFx != null && !drawFx.IsAbstract && hookedPlrMethods.Add(drawFx))
                {
                    MonoModHooks.Add(drawFx, (OrigModPlayerDrawEffects orig, ModPlayer self, PlayerDrawSet drawInfo, ref float r, ref float g, ref float b, ref float a, ref bool fullBright) =>
                    {
                        if (!ShouldProfile || Main.dedServ) { orig(self, drawInfo, ref r, ref g, ref b, ref a, ref fullBright); return; }
                        long t0 = Stopwatch.GetTimestamp();
                        orig(self, drawInfo, ref r, ref g, ref b, ref a, ref fullBright);
                        long dt = Stopwatch.GetTimestamp() - t0;
                        int pIdx = self.Index;
                        if ((uint)pIdx < (uint)_plrDrwTicks.Length)
                            _plrDrwTicks[pIdx] += dt;
                    });
                }

                MethodInfo hideLayers = mpType.GetMethod("HideDrawLayers", InstDecl, null, new[] { typeof(PlayerDrawSet) }, null);
                if (hideLayers != null && !hideLayers.IsAbstract && hookedPlrMethods.Add(hideLayers))
                {
                    MonoModHooks.Add(hideLayers, (OrigModPlayerDrawSet orig, ModPlayer self, PlayerDrawSet drawInfo) =>
                    {
                        if (!ShouldProfile || Main.dedServ) { orig(self, drawInfo); return; }
                        long t0 = Stopwatch.GetTimestamp();
                        orig(self, drawInfo);
                        long dt = Stopwatch.GetTimestamp() - t0;
                        int pIdx = self.Index;
                        if ((uint)pIdx < (uint)_plrDrwTicks.Length)
                            _plrDrwTicks[pIdx] += dt;
                    });
                }

                MethodInfo transformData = mpType.GetMethod("TransformDrawData", InstDecl, null, new[] { typeof(PlayerDrawSet) }, null);
                if (transformData != null && !transformData.IsAbstract && hookedPlrMethods.Add(transformData))
                {
                    MonoModHooks.Add(transformData, (OrigModPlayerDrawSet orig, ModPlayer self, PlayerDrawSet drawInfo) =>
                    {
                        if (!ShouldProfile || Main.dedServ) { orig(self, drawInfo); return; }
                        long t0 = Stopwatch.GetTimestamp();
                        orig(self, drawInfo);
                        long dt = Stopwatch.GetTimestamp() - t0;
                        int pIdx = self.Index;
                        if ((uint)pIdx < (uint)_plrDrwTicks.Length)
                            _plrDrwTicks[pIdx] += dt;
                    });
                }

                MethodInfo drawPlr = mpType.GetMethod("DrawPlayer", InstDecl, null, new[] { typeof(Camera) }, null);
                if (drawPlr != null && !drawPlr.IsAbstract && hookedPlrMethods.Add(drawPlr))
                {
                    MonoModHooks.Add(drawPlr, (OrigModPlayerDrawCamera orig, ModPlayer self, Camera camera) =>
                    {
                        if (!ShouldProfile || Main.dedServ) { orig(self, camera); return; }
                        long t0 = Stopwatch.GetTimestamp();
                        orig(self, camera);
                        long dt = Stopwatch.GetTimestamp() - t0;
                        int pIdx = self.Index;
                        if ((uint)pIdx < (uint)_plrDrwTicks.Length)
                            _plrDrwTicks[pIdx] += dt;
                    });
                }
            }

            // PlayerDrawLayer attribution
            var layers = PlayerDrawLayerLoader.Layers;
            var layerNames = new List<string>(layers.Count);
            var hookedLayerDraws = new HashSet<MethodInfo>();
            Type refDrawSetType = typeof(PlayerDrawSet).MakeByRefType();
            for (int i = 0; i < layers.Count; i++)
            {
                PlayerDrawLayer layer = layers[i];
                if (layer == null)
                    continue;

                short lIdx = (short)layerNames.Count;
                string layerName = (layer.Mod != null ? layer.Mod.Name : "Vanilla") + "." + (string.IsNullOrEmpty(layer.Name) ? layer.GetType().Name : layer.Name);
                layerNames.Add(layerName);
                _drwLayerToIdx[layer] = lIdx;

                MethodInfo dm = layer.GetType().GetMethod("Draw", InstDecl, null, new[] { refDrawSetType }, null);
                if (dm != null && !dm.IsAbstract && hookedLayerDraws.Add(dm))
                {
                    MonoModHooks.Add(dm, (OrigPlayerDrawLayerDraw orig, PlayerDrawLayer self, ref PlayerDrawSet drawInfo) =>
                    {
                        if (!ShouldProfile || Main.dedServ) { orig(self, ref drawInfo); return; }
                        long t0 = Stopwatch.GetTimestamp();
                        orig(self, ref drawInfo);
                        long dt = Stopwatch.GetTimestamp() - t0;
                        if (_drwLayerToIdx.TryGetValue(self, out short idx) && (uint)idx < (uint)_drwLayerTicks.Length)
                            _drwLayerTicks[idx] += dt;
                    });
                }
            }

            _drwLayerNames = layerNames.ToArray();
            _drwLayerTicks = new long[_drwLayerNames.Length];
        }

        public override void Unload()
        {
            _shouldProfileCached = false;
            if (Main.dedServ)
                return;

            if (_heavyDetoursInstalled)
            {
                _heavyDetoursInstalled = false;
                On_Main.CheckMonoliths -= HookCheckMonoliths;
                On_Main.EnsureRenderTargetContent -= HookEnsureRenderTargets;
                On_Main.RenderTiles -= HookRenderTiles;
                On_Main.RenderTiles2 -= HookRenderTiles2;
                On_Main.RenderWalls -= HookRenderWalls;
                On_Main.RenderBackground -= HookRenderBackground;
                On_Main.RenderWater -= HookRenderWater;
                On_Main.DoDraw_Tiles_Solid -= HookTilesSolid;
                On_Main.DoDraw_WallsAndBlacks -= HookWallsAndBlacks;
                On_Main.DrawBackground -= HookDrawBackground;
                On_Main.DrawBackgroundBlackFill -= HookDrawBackgroundBlackFill;
                On_Main.DrawBlack -= HookDrawBlack;
                On_Main.DrawWaters -= HookDrawWaters;
                On_Main.DrawPlayers_BehindNPCs -= HookDrawPlayersBehind;
                On_Main.DrawPlayers_AfterProjectiles -= HookDrawPlayersAfter;
                On_Main.DrawNPCs -= HookDrawNPCs;
                On_Main.DrawProjectiles -= HookDrawProjectiles;
                On_Main.DrawDust -= HookDrawDust;
                On_Main.DrawGore -= HookDrawGore;
                On_Main.DrawItems -= HookDrawItems;
                On_Main.DrawCachedProjs -= HookDrawCachedProjs;
                On_Main.DoLightTiles -= HookDoLightTiles;
                On_Main.DrawToMap -= HookDrawToMap;
                On_Main.DrawToMap_Section -= HookDrawToMapSection;
                On_Main.DrawBG -= HookDrawBG;
                On_Main.DrawStarsInBackground -= HookDrawStarsInBackground;
                On_Main.DrawSunAndMoon -= HookDrawSunAndMoon;
                On_Main.DrawCachedNPCs -= HookDrawCachedNPCs;
                On_Main.DrawRain -= HookDrawRain;
                On_Main.DrawWires -= HookDrawWires;
                On_Main.DrawPlayerChatBubbles -= HookDrawPlayerChatBubbles;
                On_FilterManager.EndCapture -= HookEndCapture;
                On_Main.DrawInterface -= HookDrawInterface;
                On_Projectile.Update -= HookProjectileUpdate;
                On_NPC.UpdateNPC -= HookNpcUpdate;
                On_Netplay.UpdateInMainThread -= HookNetplayUpdate;
                On_MessageBuffer.GetData -= HookMessageBufferGetData;
                On_WorldGen.UpdateWorld -= HookUpdateWorld;
                On_Main.UpdateTime -= HookUpdateTime;
                On_Main.UpdateUIStates -= HookUpdateUIStates;
            }

            _sysToModIdx.Clear();
            _sysToSysIdx.Clear();
            _drwLayerToIdx.Clear();
            _uiTicksByLayer.Clear();
            _uiLayerSumTicks = 0;
            _modNames = Array.Empty<string>();
            _projModIdx = Array.Empty<short>();
            _npcModIdx = Array.Empty<short>();
            _projTicksByMod = Array.Empty<long>();
            _npcTicksByMod = Array.Empty<long>();
            _ptilTicksByMod = Array.Empty<long>();
            _plrNames = Array.Empty<string>();
            _plrDrwNames = Array.Empty<string>();
            _plrUpdTicks = Array.Empty<long>();
            _plrDrwTicks = Array.Empty<long>();
            _drwLayerNames = Array.Empty<string>();
            _drwLayerTicks = Array.Empty<long>();
            _sysNames = Array.Empty<string>();
            _sysUpdTicks = Array.Empty<long>();
        }

        private static double Smooth(double prev, double cur)
        {
            return prev <= 0.0001 ? cur : (prev * 0.88 + cur * 0.12);
        }

        private static DrawStage EnterStage(DrawStage stage)
        {
            long now = Stopwatch.GetTimestamp();
            DrawStage prev = _activeStage;
            if (prev != DrawStage.None)
                _frameStageMs[(int)prev] += (now - _activeStageStartTs) * MsPerTick;

            _activeStage = stage;
            _activeStageStartTs = now;
            return prev;
        }

        private static void ExitStage(DrawStage prevStage)
        {
            long now = Stopwatch.GetTimestamp();
            DrawStage cur = _activeStage;
            if (cur != DrawStage.None)
                _frameStageMs[(int)cur] += (now - _activeStageStartTs) * MsPerTick;

            _activeStage = prevStage;
            _activeStageStartTs = now;
        }

        public override void PreUpdateEntities()
        {
            RefreshShouldProfile();
            _worldUpdateExecuted = true;
            _tickPlrMs = 0;
            _tickNpcMs = 0;
            _tickProjMs = 0;
            _tickDustMs = 0;
            _tickSysMs = 0;
        }

        public override void PreUpdatePlayers()
        {
            if (!Main.dedServ && ShouldProfile) _updSw.Restart();
        }

        public override void PostUpdatePlayers()
        {
            if (!Main.dedServ && ShouldProfile) _tickPlrMs = _updSw.Elapsed.TotalMilliseconds;
        }

        public override void PreUpdateNPCs()
        {
            if (!Main.dedServ && ShouldProfile) _updSw.Restart();
        }

        public override void PostUpdateNPCs()
        {
            if (!Main.dedServ && ShouldProfile) _tickNpcMs = _updSw.Elapsed.TotalMilliseconds;
        }

        public override void PreUpdateProjectiles()
        {
            if (!Main.dedServ && ShouldProfile) _updSw.Restart();
        }

        public override void PostUpdateProjectiles()
        {
            if (!Main.dedServ && ShouldProfile) _tickProjMs = _updSw.Elapsed.TotalMilliseconds;
        }

        public override void PreUpdateDusts()
        {
            if (!Main.dedServ && ShouldProfile) _updSw.Restart();
        }

        public override void PostUpdateDusts()
        {
            if (!Main.dedServ && ShouldProfile)
            {
                _tickDustMs = _updSw.Elapsed.TotalMilliseconds;
                _updSw.Restart();
            }
        }

        public override void PostUpdateEverything()
        {
            if (Main.dedServ || !ShouldProfile)
                return;

            _tickSysMs = _updSw.Elapsed.TotalMilliseconds;
            _ticksInWindow++;
            SmoothedPlrMs = Smooth(SmoothedPlrMs, _tickPlrMs);
            SmoothedNpcMs = Smooth(SmoothedNpcMs, _tickNpcMs);
            SmoothedProjMs = Smooth(SmoothedProjMs, _tickProjMs);
            SmoothedDustMs = Smooth(SmoothedDustMs, _tickDustMs);
            SmoothedSysMs = Smooth(SmoothedSysMs, _tickSysMs);
            SmoothedNetMs = Smooth(SmoothedNetMs, _tickNetMs);
            SmoothedPreEntMs = Smooth(SmoothedPreEntMs, _tickPreEntMs);
            SmoothedWorldGenMs = Smooth(SmoothedWorldGenMs, _tickWorldGenMs);
            SmoothedUpdTimeMs = Smooth(SmoothedUpdTimeMs, _tickUpdTimeMs);
            SmoothedUiUpdMs = Smooth(SmoothedUiUpdMs, _tickUiUpdMs);
            _tickNetMs = 0;
            _tickPreEntMs = 0;
            _tickWorldGenMs = 0;
            _tickUpdTimeMs = 0;
            _tickUiUpdMs = 0;

            long now = Stopwatch.GetTimestamp();
            double allocElapsedSec = (double)(now - _lastAllocTimestamp) / Stopwatch.Frequency;
            if (allocElapsedSec >= 0.5)
            {
                long curAlloc = GC.GetAllocatedBytesForCurrentThread();
                long delta = curAlloc - _lastAllocBytes;
                if (delta >= 0)
                    MainThreadAllocMbPerSec = (delta / (1024.0 * 1024.0)) / allocElapsedSec;
                _lastAllocBytes = curAlloc;
                _lastAllocTimestamp = now;
            }

            double logElapsedSec = (double)(now - _lastLogTimestamp) / Stopwatch.Frequency;
            if (logElapsedSec >= 10.0)
            {
                int g0 = GC.CollectionCount(0);
                int g1 = GC.CollectionCount(1);
                int g2 = GC.CollectionCount(2);
                Gen0Delta10s = g0 - _lastGen0;
                Gen1Delta10s = g1 - _lastGen1;
                Gen2Delta10s = g2 - _lastGen2;
                _lastGen0 = g0;
                _lastGen1 = g1;
                _lastGen2 = g2;
                _lastLogTimestamp = now;

                OptimizerConfig cfg = OptimizerConfig.Instance ?? ModContent.GetInstance<OptimizerConfig>();
                if (cfg != null && cfg.LogPerfToClientLog && !Main.gameMenu)
                {
                    double fps = OptimizerHUDSystem.CurrentFPS;
                    double totalUpd = MultiCoreRenderSystem.SmoothedUpdateMs;
                    double totalDrw = MultiCoreRenderSystem.SmoothedDrawMs;
                    long memMb = GC.GetTotalMemory(false) / (1024 * 1024);

                    Mod.Logger.Info(
                        $"[Perf] FPS:{fps:F0} | Upd:{totalUpd:F1}ms(Plr:{SmoothedPlrMs:F1} NPC:{SmoothedNpcMs:F1} Proj:{SmoothedProjMs:F1} Dust:{SmoothedDustMs:F1} Sys:{SmoothedSysMs:F1}) | " +
                        $"Drw:{totalDrw:F1}ms(Mon:{SmoothedDrawMonolithsMs:F1} RT:{SmoothedDrawRenderTargetsMs:F1} Til:{SmoothedDrawTilesMs:F1} Wal:{SmoothedDrawWallsMs:F1} BG:{SmoothedDrawBgMs:F1} Plr:{SmoothedDrawPlayersMs:F1} NPC:{SmoothedDrawNpcMs:F1} Prj:{SmoothedDrawProjMs:F1} Dst:{SmoothedDrawDustMs:F1} FX:{SmoothedPostFxMs:F1} UI:{SmoothedUiMs:F1} Oth:{SmoothedDrawOtherMs:F1}) | " +
                        $"Alloc:{MainThreadAllocMbPerSec:F1}MB/s GC(0/1/2):{Gen0Delta10s}/{Gen1Delta10s}/{Gen2Delta10s} Heap:{memMb}MB SavedPass/s:{MultiCoreRenderSystem.SavedRtPassesPerSec}"
                    );

                    int activeProj = 0;
                    for (int i = 0; i < Main.maxProjectiles; i++)
                        if (Main.projectile[i].active) activeProj++;
                    int activeNpc = 0;
                    for (int i = 0; i < Main.maxNPCs; i++)
                        if (Main.npc[i].active) activeNpc++;

                    long curCD = OptimizerHooksSystem.CulledDustsTotal;
                    long curCL = OptimizerHooksSystem.CulledLightsTotal;
                    int cdPerSec = (int)Math.Round((curCD - _lastCulledDusts) / logElapsedSec);
                    int clPerSec = (int)Math.Round((curCL - _lastCulledLights) / logElapsedSec);
                    _lastCulledDusts = curCD;
                    _lastCulledLights = curCL;

                    int winTicks = Math.Max(1, _ticksInWindow);
                    _ticksInWindow = 0;
                    int winDraws = Math.Max(1, _drawFramesInWindow);
                    _drawFramesInWindow = 0;
                    int pktsPerSec = (int)Math.Round(_netPktsInWindow / logElapsedSec);
                    _netPktsInWindow = 0;

                    string topProj = FormatTop3AndReset(_projTicksByMod, _modNames, winTicks);
                    string topNpc = FormatTop3AndReset(_npcTicksByMod, _modNames, winTicks);
                    string topPtil = FormatTop3AndReset(_ptilTicksByMod, _modNames, winDraws);
                    string topPlrUpd = FormatTop3AndReset(_plrUpdTicks, _plrNames, winTicks);
                    string topPlrDrw = FormatTop3PlrDrwAndReset(winDraws);
                    string topSysUpd = FormatTop3AndReset(_sysUpdTicks, _sysNames, winTicks);
                    double uiLayerAvgMs = (_uiLayerSumTicks * MsPerTick) / winDraws;
                    _uiLayerSumTicks = 0;
                    double uiWrapMs = Math.Max(0.0, SmoothedUiMs - uiLayerAvgMs);
                    string topUi = FormatTop3UiAndReset(winDraws);
                    string uiWrapText = uiWrapMs >= 0.2 ? $" UIWrap:{uiWrapMs:F1}ms" : string.Empty;

                    Mod.Logger.Info(
                        $"[PerfTop] Active(P:{activeProj} N:{activeNpc} D:{OptimizerHooksSystem.ActiveDustEstimate}) | " +
                        $"RT(Ens:{SmoothedDrawEnsureRtMs:F1} Til:{SmoothedDrawRenderTilesMs:F1} Wal:{SmoothedDrawWbwRtMs:F1} BG:{SmoothedDrawRenderBgRtMs:F1} Wat:{SmoothedDrawRenderWaterRtMs:F1}) | " +
                        $"Oth(CPrj:{SmoothedCachedProjsMs:F1} PTil:{SmoothedPostDrawTilesMs:F1} PIntf:{SmoothedPostDrawIntfMs:F1} Rest:{SmoothedDrawOtherMs:F1}) | " +
                        $"TopProj({topProj}) | TopNPC({topNpc}) | Culled/s(D:{cdPerSec} L:{clPerSec})"
                    );
                    Mod.Logger.Info(
                        $"[PerfDeep] UpdExtra(Net:{SmoothedNetMs:F1}ms PreE:{SmoothedPreEntMs:F1}ms WG:{SmoothedWorldGenMs:F1}ms Time:{SmoothedUpdTimeMs:F1}ms UI:{SmoothedUiUpdMs:F1}ms Pkts/s:{pktsPerSec}) | " +
                        $"TopPlrUpd({topPlrUpd}) | TopPlrDrw({topPlrDrw}) | TopSysUpd({topSysUpd}) | TopPTil({topPtil}) | TopUI({topUi}){uiWrapText}"
                    );
                    Mod.Logger.Info(
                        $"[PerfDrawOth] Lgt:{SmoothedDrawLightingMs:F1}ms Map:{SmoothedDrawMapMs:F1}ms SkyBG:{SmoothedDrawSkyBgMs:F1}ms Ovl:{SmoothedDrawOverlaysMs:F1}ms " +
                        $"CNpc:{SmoothedDrawCachedNpcsMs:F1}ms Rain:{SmoothedDrawRainMs:F1}ms Wire:{SmoothedDrawWiresMs:F1}ms Chat:{SmoothedDrawChatMs:F1}ms Rest:{SmoothedDrawOtherMs:F1}ms"
                    );
                }
            }
        }

        private static string FormatTop3UiAndReset(int winDraws)
        {
            if (_uiTicksByLayer.Count == 0)
                return "-";

            string k0 = null, k1 = null, k2 = null;
            long v0 = 0, v1 = 0, v2 = 0;
            foreach (KeyValuePair<string, long> kv in _uiTicksByLayer)
            {
                long v = kv.Value;
                if (v <= 0) continue;
                if (v > v0) { v2 = v1; k2 = k1; v1 = v0; k1 = k0; v0 = v; k0 = kv.Key; }
                else if (v > v1) { v2 = v1; k2 = k1; v1 = v; k1 = kv.Key; }
                else if (v > v2) { v2 = v; k2 = kv.Key; }
            }
            _uiTicksByLayer.Clear();
            _uiLayerSumTicks = 0;

            _topSb.Clear();
            AppendUiEntry(_topSb, k0, v0, winDraws);
            AppendUiEntry(_topSb, k1, v1, winDraws);
            AppendUiEntry(_topSb, k2, v2, winDraws);
            return _topSb.Length > 0 ? _topSb.ToString() : "-";
        }

        private static void AppendUiEntry(StringBuilder sb, string name, long ticks, int winDraws)
        {
            if (name == null || ticks <= 0)
                return;
            double msPerFrame = (ticks * MsPerTick) / winDraws;
            if (msPerFrame < 0.05)
                return;
            if (sb.Length > 0)
                sb.Append(' ');
            sb.Append(name).Append(':').Append(msPerFrame.ToString("F2")).Append("ms");
        }

        private static string FormatTop3AndReset(long[] ticksByEntry, string[] names, int winTicks)
        {
            if (ticksByEntry.Length == 0 || names.Length == 0)
                return "-";

            int len = Math.Min(ticksByEntry.Length, names.Length);
            int i0 = -1, i1 = -1, i2 = -1;
            long v0 = 0, v1 = 0, v2 = 0;
            for (int i = 0; i < len; i++)
            {
                long v = ticksByEntry[i];
                ticksByEntry[i] = 0;
                if (v <= 0) continue;
                if (v > v0) { v2 = v1; i2 = i1; v1 = v0; i1 = i0; v0 = v; i0 = i; }
                else if (v > v1) { v2 = v1; i2 = i1; v1 = v; i1 = i; }
                else if (v > v2) { v2 = v; i2 = i; }
            }

            _topSb.Clear();
            AppendNamedEntry(_topSb, names, i0, v0, winTicks);
            AppendNamedEntry(_topSb, names, i1, v1, winTicks);
            AppendNamedEntry(_topSb, names, i2, v2, winTicks);
            return _topSb.Length > 0 ? _topSb.ToString() : "-";
        }

        private static string FormatTop3PlrDrwAndReset(int winDraws)
        {
            int lLen = Math.Min(_drwLayerTicks.Length, _drwLayerNames.Length);
            int pLen = Math.Min(_plrDrwTicks.Length, _plrDrwNames.Length);
            if (lLen == 0 && pLen == 0)
                return "-";

            int i0 = -1, i1 = -1, i2 = -1;
            long v0 = 0, v1 = 0, v2 = 0;

            for (int i = 0; i < lLen; i++)
            {
                long v = _drwLayerTicks[i];
                _drwLayerTicks[i] = 0;
                if (v <= 0) continue;
                if (v > v0) { v2 = v1; i2 = i1; v1 = v0; i1 = i0; v0 = v; i0 = i; }
                else if (v > v1) { v2 = v1; i2 = i1; v1 = v; i1 = i; }
                else if (v > v2) { v2 = v; i2 = i; }
            }

            for (int i = 0; i < pLen; i++)
            {
                long v = _plrDrwTicks[i];
                _plrDrwTicks[i] = 0;
                if (v <= 0) continue;
                int enc = lLen + i;
                if (v > v0) { v2 = v1; i2 = i1; v1 = v0; i1 = i0; v0 = v; i0 = enc; }
                else if (v > v1) { v2 = v1; i2 = i1; v1 = v; i1 = enc; }
                else if (v > v2) { v2 = v; i2 = enc; }
            }

            _topSb.Clear();
            AppendPlrDrwEntry(_topSb, i0, v0, lLen, winDraws);
            AppendPlrDrwEntry(_topSb, i1, v1, lLen, winDraws);
            AppendPlrDrwEntry(_topSb, i2, v2, lLen, winDraws);
            return _topSb.Length > 0 ? _topSb.ToString() : "-";
        }

        private static void AppendPlrDrwEntry(StringBuilder sb, int encIdx, long ticks, int lLen, int winDraws)
        {
            if (encIdx < 0 || ticks <= 0)
                return;
            string name = encIdx < lLen ? _drwLayerNames[encIdx] : _plrDrwNames[encIdx - lLen];
            if (name == null)
                return;
            double msPerDraw = (ticks * MsPerTick) / winDraws;
            if (msPerDraw < 0.01)
                return;
            if (sb.Length > 0)
                sb.Append(' ');
            sb.Append(name).Append(':').Append(msPerDraw.ToString("F2")).Append("ms");
        }

        private static void AppendNamedEntry(StringBuilder sb, string[] names, int idx, long ticks, int winTicks)
        {
            if (idx < 0 || ticks <= 0 || names[idx] == null)
                return;
            double msPerTick = (ticks * MsPerTick) / winTicks;
            if (msPerTick < 0.01)
                return;
            if (sb.Length > 0)
                sb.Append(' ');
            sb.Append(names[idx]).Append(':').Append(msPerTick.ToString("F2")).Append("ms");
        }

        internal static void OnDrawFrameCompleted(double totalDrawMs)
        {
            OptimizerHUDSystem.SampleFrameTiming();

            if (!ShouldProfile)
                return;

            _drawFramesInWindow++;

            double sumMeasured = 0;
            for (int i = 0; i < _frameStageMs.Length; i++)
                sumMeasured += _frameStageMs[i];

            double otherMs = Math.Max(0.0, totalDrawMs - sumMeasured);

            SmoothedDrawMonolithsMs = Smooth(SmoothedDrawMonolithsMs, _frameStageMs[(int)DrawStage.Monoliths]);
            SmoothedDrawEnsureRtMs = Smooth(SmoothedDrawEnsureRtMs, _frameStageMs[(int)DrawStage.EnsureRT]);
            SmoothedDrawRenderTilesMs = Smooth(SmoothedDrawRenderTilesMs, _frameStageMs[(int)DrawStage.RenderTiles]);
            SmoothedDrawWbwRtMs = Smooth(SmoothedDrawWbwRtMs, _frameStageMs[(int)DrawStage.RenderTargets]);
            SmoothedDrawRenderBgRtMs = Smooth(SmoothedDrawRenderBgRtMs, _frameStageMs[(int)DrawStage.RenderBG]);
            SmoothedDrawRenderWaterRtMs = Smooth(SmoothedDrawRenderWaterRtMs, _frameStageMs[(int)DrawStage.RenderWater]);
            SmoothedDrawRenderTargetsMs = SmoothedDrawEnsureRtMs + SmoothedDrawRenderTilesMs + SmoothedDrawWbwRtMs + SmoothedDrawRenderBgRtMs + SmoothedDrawRenderWaterRtMs;
            SmoothedDrawTilesMs = Smooth(SmoothedDrawTilesMs, _frameStageMs[(int)DrawStage.Tiles]);
            SmoothedDrawWallsMs = Smooth(SmoothedDrawWallsMs, _frameStageMs[(int)DrawStage.Walls]);
            SmoothedDrawBgMs = Smooth(SmoothedDrawBgMs, _frameStageMs[(int)DrawStage.BackgroundAndLight]);
            SmoothedDrawPlayersMs = Smooth(SmoothedDrawPlayersMs, _frameStageMs[(int)DrawStage.Players]);
            SmoothedDrawNpcMs = Smooth(SmoothedDrawNpcMs, _frameStageMs[(int)DrawStage.NPCs]);
            SmoothedDrawProjMs = Smooth(SmoothedDrawProjMs, _frameStageMs[(int)DrawStage.Projectiles]);
            SmoothedDrawDustMs = Smooth(SmoothedDrawDustMs, _frameStageMs[(int)DrawStage.DustAndMisc]);
            SmoothedPostFxMs = Smooth(SmoothedPostFxMs, _frameStageMs[(int)DrawStage.PostFX]);
            SmoothedUiMs = Smooth(SmoothedUiMs, _frameStageMs[(int)DrawStage.UI]);
            SmoothedCachedProjsMs = Smooth(SmoothedCachedProjsMs, _frameStageMs[(int)DrawStage.CachedProjs]);
            SmoothedPostDrawTilesMs = Smooth(SmoothedPostDrawTilesMs, _frameStageMs[(int)DrawStage.PostDrawTiles]);
            SmoothedPostDrawIntfMs = Smooth(SmoothedPostDrawIntfMs, _frameStageMs[(int)DrawStage.PostDrawIntf]);
            SmoothedDrawLightingMs = Smooth(SmoothedDrawLightingMs, _frameStageMs[(int)DrawStage.Lighting]);
            SmoothedDrawMapMs = Smooth(SmoothedDrawMapMs, _frameStageMs[(int)DrawStage.DrawMap]);
            SmoothedDrawSkyBgMs = Smooth(SmoothedDrawSkyBgMs, _frameStageMs[(int)DrawStage.DrawSkyBG]);
            SmoothedDrawOverlaysMs = Smooth(SmoothedDrawOverlaysMs, _frameStageMs[(int)DrawStage.Overlays]);
            SmoothedDrawCachedNpcsMs = Smooth(SmoothedDrawCachedNpcsMs, _frameStageMs[(int)DrawStage.CachedNPCs]);
            SmoothedDrawRainMs = Smooth(SmoothedDrawRainMs, _frameStageMs[(int)DrawStage.Rain]);
            SmoothedDrawWiresMs = Smooth(SmoothedDrawWiresMs, _frameStageMs[(int)DrawStage.Wires]);
            SmoothedDrawChatMs = Smooth(SmoothedDrawChatMs, _frameStageMs[(int)DrawStage.PlayerChat]);
            SmoothedDrawOtherMs = Smooth(SmoothedDrawOtherMs, otherMs);

            Array.Clear(_frameStageMs, 0, _frameStageMs.Length);
        }

        private static void HookCheckMonoliths(On_Main.orig_CheckMonoliths orig)
        {
            if (!ShouldProfile) { orig(); return; }
            DrawStage prev = EnterStage(DrawStage.Monoliths);
            try { orig(); } finally { ExitStage(prev); }
        }

        private static void HookEnsureRenderTargets(On_Main.orig_EnsureRenderTargetContent orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.EnsureRT);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookRenderTiles(On_Main.orig_RenderTiles orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.RenderTiles);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookRenderTiles2(On_Main.orig_RenderTiles2 orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.RenderTiles);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookRenderWalls(On_Main.orig_RenderWalls orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.RenderTargets);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookRenderBackground(On_Main.orig_RenderBackground orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.RenderBG);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookRenderWater(On_Main.orig_RenderWater orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.RenderWater);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookTilesSolid(On_Main.orig_DoDraw_Tiles_Solid orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.Tiles);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookWallsAndBlacks(On_Main.orig_DoDraw_WallsAndBlacks orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.Walls);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookDrawBackground(On_Main.orig_DrawBackground orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.BackgroundAndLight);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookDrawBackgroundBlackFill(On_Main.orig_DrawBackgroundBlackFill orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.BackgroundAndLight);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookDrawBlack(On_Main.orig_DrawBlack orig, Main self, bool force)
        {
            if (!ShouldProfile) { orig(self, force); return; }
            DrawStage prev = EnterStage(DrawStage.BackgroundAndLight);
            try { orig(self, force); } finally { ExitStage(prev); }
        }

        private static void HookDrawWaters(On_Main.orig_DrawWaters orig, Main self, bool isBackground)
        {
            if (!ShouldProfile) { orig(self, isBackground); return; }
            DrawStage prev = EnterStage(DrawStage.BackgroundAndLight);
            try { orig(self, isBackground); } finally { ExitStage(prev); }
        }

        private static void HookDrawPlayersBehind(On_Main.orig_DrawPlayers_BehindNPCs orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.Players);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookDrawPlayersAfter(On_Main.orig_DrawPlayers_AfterProjectiles orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.Players);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookDrawNPCs(On_Main.orig_DrawNPCs orig, Main self, bool behindTiles)
        {
            if (!ShouldProfile) { orig(self, behindTiles); return; }
            DrawStage prev = EnterStage(DrawStage.NPCs);
            try { orig(self, behindTiles); } finally { ExitStage(prev); }
        }

        private static void HookDrawProjectiles(On_Main.orig_DrawProjectiles orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.Projectiles);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookDrawDust(On_Main.orig_DrawDust orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.DustAndMisc);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookDrawGore(On_Main.orig_DrawGore orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.DustAndMisc);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookDrawItems(On_Main.orig_DrawItems orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.DustAndMisc);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookEndCapture(On_FilterManager.orig_EndCapture orig, FilterManager self, RenderTarget2D finalTexture, RenderTarget2D screenTarget1, RenderTarget2D screenTarget2, Color clearColor)
        {
            if (!ShouldProfile) { orig(self, finalTexture, screenTarget1, screenTarget2, clearColor); return; }
            DrawStage prev = EnterStage(DrawStage.PostFX);
            try { orig(self, finalTexture, screenTarget1, screenTarget2, clearColor); } finally { ExitStage(prev); }
        }

        private static void HookDrawInterface(On_Main.orig_DrawInterface orig, Main self, GameTime gameTime)
        {
            if (!ShouldProfile) { orig(self, gameTime); return; }
            DrawStage prev = EnterStage(DrawStage.UI);
            try { orig(self, gameTime); } finally { ExitStage(prev); }
        }

        private static void HookDrawCachedProjs(On_Main.orig_DrawCachedProjs orig, Main self, System.Collections.Generic.List<int> projCache, bool startSpriteBatch)
        {
            if (!ShouldProfile) { orig(self, projCache, startSpriteBatch); return; }
            DrawStage prev = EnterStage(DrawStage.CachedProjs);
            try { orig(self, projCache, startSpriteBatch); } finally { ExitStage(prev); }
        }

        private static void HookDoLightTiles(On_Main.orig_DoLightTiles orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.Lighting);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookDrawToMap(On_Main.orig_DrawToMap orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.DrawMap);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookDrawToMapSection(On_Main.orig_DrawToMap_Section orig, Main self, int secX, int secY)
        {
            if (!ShouldProfile) { orig(self, secX, secY); return; }
            DrawStage prev = EnterStage(DrawStage.DrawMap);
            try { orig(self, secX, secY); } finally { ExitStage(prev); }
        }

        private static void HookDrawBG(On_Main.orig_DrawBG orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.DrawSkyBG);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookDrawStarsInBackground(On_Main.orig_DrawStarsInBackground orig, Main self, Main.SceneArea sceneArea, bool artificial)
        {
            if (!ShouldProfile) { orig(self, sceneArea, artificial); return; }
            DrawStage prev = EnterStage(DrawStage.DrawSkyBG);
            try { orig(self, sceneArea, artificial); } finally { ExitStage(prev); }
        }

        private static void HookDrawSunAndMoon(On_Main.orig_DrawSunAndMoon orig, Main self, Main.SceneArea sceneArea, Color moonColor, Color sunColor, float tempMushroomInfluence)
        {
            if (!ShouldProfile) { orig(self, sceneArea, moonColor, sunColor, tempMushroomInfluence); return; }
            DrawStage prev = EnterStage(DrawStage.DrawSkyBG);
            try { orig(self, sceneArea, moonColor, sunColor, tempMushroomInfluence); } finally { ExitStage(prev); }
        }

        private static void HookDrawCachedNPCs(On_Main.orig_DrawCachedNPCs orig, Main self, List<int> npcCache, bool behindTiles)
        {
            if (!ShouldProfile) { orig(self, npcCache, behindTiles); return; }
            DrawStage prev = EnterStage(DrawStage.CachedNPCs);
            try { orig(self, npcCache, behindTiles); } finally { ExitStage(prev); }
        }

        private static void HookDrawRain(On_Main.orig_DrawRain orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.Rain);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookDrawWires(On_Main.orig_DrawWires orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.Wires);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookDrawPlayerChatBubbles(On_Main.orig_DrawPlayerChatBubbles orig, Main self)
        {
            if (!ShouldProfile) { orig(self); return; }
            DrawStage prev = EnterStage(DrawStage.PlayerChat);
            try { orig(self); } finally { ExitStage(prev); }
        }

        private static void HookUpdateWorld(On_WorldGen.orig_UpdateWorld orig)
        {
            if (!ShouldProfile || Main.dedServ) { orig(); return; }
            long t0 = Stopwatch.GetTimestamp();
            orig();
            _tickWorldGenMs += (Stopwatch.GetTimestamp() - t0) * MsPerTick;
        }

        private static void HookUpdateTime(On_Main.orig_UpdateTime orig)
        {
            if (!ShouldProfile || Main.dedServ) { orig(); return; }
            long t0 = Stopwatch.GetTimestamp();
            orig();
            _tickUpdTimeMs += (Stopwatch.GetTimestamp() - t0) * MsPerTick;
        }

        private static void HookUpdateUIStates(On_Main.orig_UpdateUIStates orig, GameTime gameTime)
        {
            if (!ShouldProfile || Main.dedServ) { orig(gameTime); return; }
            long t0 = Stopwatch.GetTimestamp();
            orig(gameTime);
            _tickUiUpdMs += (Stopwatch.GetTimestamp() - t0) * MsPerTick;
        }

        private static void HookProjectileUpdate(On_Projectile.orig_Update orig, Projectile self, int i)
        {
            if (!ShouldProfile || Main.dedServ)
            {
                orig(self, i);
                return;
            }
            long t0 = Stopwatch.GetTimestamp();
            orig(self, i);
            long dt = Stopwatch.GetTimestamp() - t0;
            int t = self.type;
            if ((uint)t < (uint)_projModIdx.Length)
                _projTicksByMod[_projModIdx[t]] += dt;
        }

        private static void HookNpcUpdate(On_NPC.orig_UpdateNPC orig, NPC self, int i)
        {
            if (!ShouldProfile || Main.dedServ)
            {
                orig(self, i);
                return;
            }
            long t0 = Stopwatch.GetTimestamp();
            orig(self, i);
            long dt = Stopwatch.GetTimestamp() - t0;
            int t = self.type;
            if ((uint)t < (uint)_npcModIdx.Length)
                _npcTicksByMod[_npcModIdx[t]] += dt;
        }

        private static void HookNetplayUpdate(On_Netplay.orig_UpdateInMainThread orig)
        {
            if (!ShouldProfile || Main.dedServ)
            {
                orig();
                return;
            }
            long t0 = Stopwatch.GetTimestamp();
            orig();
            _tickNetMs += (Stopwatch.GetTimestamp() - t0) * MsPerTick;
        }

        private static void HookMessageBufferGetData(On_MessageBuffer.orig_GetData orig, MessageBuffer self, int start, int length, out int messageType)
        {
            if (ShouldProfile && !Main.dedServ)
                _netPktsInWindow++;
            orig(self, start, length, out messageType);
        }
    }
}
