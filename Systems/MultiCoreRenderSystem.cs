using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using Terraria;
using Terraria.Graphics;
using Terraria.Graphics.Renderers;
using Terraria.ModLoader;
using Terraria.UI;

namespace ModpackOptimizer.Systems
{
    /// <summary>
    /// Low-level engine rendering optimizations:
    /// 1) Eliminates the per-call DepthStencilState native/managed allocation in Main.RenderWalls.
    /// 2) Throttles redundant RenderBackground / RenderWalls / RenderWater / RenderTiles RT redraws
    ///    when the camera remains inside Main.offScreenRange overscan padding and tiles/walls haven't changed,
    ///    and skips redundant RT/lighting/map-section work on HighFPSSupport partial/interpolated frames.
    /// 3) Eliminates per-frame heap allocations in Main.DrawInterface and Main.DrawPlayers_* LINQ filters.
    /// 4) Measures clean CPU Update vs Draw frame timings for the F8 performance HUD.
    /// </summary>
    public class MultiCoreRenderSystem : ModSystem
    {
        private sealed class EmptyPlayerEnumerable : IEnumerable<Player>, IEnumerator<Player>
        {
            public static readonly EmptyPlayerEnumerable Instance = new EmptyPlayerEnumerable();
            public Player Current => null;
            object IEnumerator.Current => null;
            public IEnumerator<Player> GetEnumerator() => this;
            IEnumerator IEnumerable.GetEnumerator() => this;
            public bool MoveNext() => false;
            public void Reset() { }
            public void Dispose() { }
        }

        private static DepthStencilState _cachedWallDepthState;

        private static bool _wallsDirty = true;
        private static bool _backgroundDirty = true;
        private static bool _waterDirty = true;
        private static bool _tilesDirty = true;
        private static bool _tiles2Dirty = true;

        private static Vector2 _lastWallPos;
        private static Vector2 _lastBgPos;
        private static Vector2 _lastWaterPos;
        private static Vector2 _lastTilePos;
        private static Vector2 _lastTile2Pos;

        private static int _wallSkipCount;
        private static int _bgSkipCount;
        private static int _waterSkipCount;
        private static int _tileSkipCount;
        private static int _tile2SkipCount;

        private static int _lastOffScreenRange = -1;
        private static int _lastLightMode = -1;
        private static float _lastGfxQuality = -1f;

        // Partial-tick (HighFPSSupport interpolated frame) state
        private static uint _lastDrawUpdateCount = uint.MaxValue;
        private static bool _inDoDraw;
        private static bool _isSameTickDrawFrame;
        private static bool _renderNowThisFrame;
        private static bool _hasRunLightTiles;
        private static Vector2 _lastLightTilesCamPos;

        // Zero-alloc reusable collections for Main.DrawInterface & PotionOfReturnRenderer
        private static readonly List<GameInterfaceLayer> _reusableInterfaceLayers = new List<GameInterfaceLayer>(96);
        private static readonly List<Player> _potionReturnScratch = new List<Player>(4);
        private static bool _inDrawInterface;

        // Per-frame timing & saved-pass telemetry
        private static readonly Stopwatch _updateSw = new Stopwatch();
        private static readonly Stopwatch _drawSw = new Stopwatch();
        private static double _updateMsSmoothed;
        private static double _drawMsSmoothed;
        private static double _lastRawDrawMs;
        private static int _savedRtPassesAccum;
        private static int _savedRtPassesPerSec;
        private static int _secFrameCounter;
        private static long _lastRateTimestamp;

        public static double SmoothedUpdateMs => _updateMsSmoothed;
        public static double SmoothedDrawMs => _drawMsSmoothed;
        public static double LastRawDrawMs => _lastRawDrawMs;
        public static int SavedRtPassesPerSec => _savedRtPassesPerSec;
        public static bool PatchedRenderWallsDepthState { get; private set; }

        public override void Load()
        {
            if (Main.dedServ)
                return;

            _lastRateTimestamp = Stopwatch.GetTimestamp();

            IL_Main.RenderWalls += PatchRenderWallsDepthState;
            IL_Main.DrawInterface += PatchDrawInterfaceReuseList;
            IL_Main.DrawPlayers_BehindNPCs += PatchDrawPlayersLinq;
            IL_Main.DrawPlayers_AfterProjectiles += PatchDrawPlayersLinq;

            On_Main.RenderWalls += HookRenderWalls;
            On_Main.RenderTiles += HookRenderTiles;
            On_Main.RenderTiles2 += HookRenderTiles2;
            On_Main.RenderBackground += HookRenderBackground;
            On_Main.RenderWater += HookRenderWater;
            On_Main.DrawInterface += HookDrawInterfaceGuard;
            On_Lighting.LightTiles += HookLightTiles;
            On_WorldSections.GetNextMapDraw += HookGetNextMapDraw;
            On_WorldGen.SquareTileFrame += HookSquareTileFrame;
            On_WorldGen.SquareWallFrame += HookSquareWallFrame;
            On_Main.DoUpdate += HookDoUpdate;
            On_Main.DoDraw += HookDoDraw;
        }

        public override void Unload()
        {
            if (Main.dedServ)
                return;

            IL_Main.RenderWalls -= PatchRenderWallsDepthState;
            IL_Main.DrawInterface -= PatchDrawInterfaceReuseList;
            IL_Main.DrawPlayers_BehindNPCs -= PatchDrawPlayersLinq;
            IL_Main.DrawPlayers_AfterProjectiles -= PatchDrawPlayersLinq;

            On_Main.RenderWalls -= HookRenderWalls;
            On_Main.RenderTiles -= HookRenderTiles;
            On_Main.RenderTiles2 -= HookRenderTiles2;
            On_Main.RenderBackground -= HookRenderBackground;
            On_Main.RenderWater -= HookRenderWater;
            On_Main.DrawInterface -= HookDrawInterfaceGuard;
            On_Lighting.LightTiles -= HookLightTiles;
            On_WorldSections.GetNextMapDraw -= HookGetNextMapDraw;
            On_WorldGen.SquareTileFrame -= HookSquareTileFrame;
            On_WorldGen.SquareWallFrame -= HookSquareWallFrame;
            On_Main.DoUpdate -= HookDoUpdate;
            On_Main.DoDraw -= HookDoDraw;

            _reusableInterfaceLayers.Clear();
            _potionReturnScratch.Clear();
            _inDrawInterface = false;
            _inDoDraw = false;
            _hasRunLightTiles = false;

            DepthStencilState state = Interlocked.Exchange(ref _cachedWallDepthState, null);
            if (state != null)
            {
                Main.RunOnMainThread(() =>
                {
                    try { state.Dispose(); } catch { }
                });
            }

            PatchedRenderWallsDepthState = false;
        }

        public override void OnWorldLoad()
        {
            InvalidateAllTargets();
            _hasRunLightTiles = false;
            _lastDrawUpdateCount = uint.MaxValue;
        }

        public override void ClearWorld()
        {
            InvalidateAllTargets();
            _hasRunLightTiles = false;
            _lastDrawUpdateCount = uint.MaxValue;
        }

        public static void InvalidateAllTargets()
        {
            _wallsDirty = true;
            _backgroundDirty = true;
            _waterDirty = true;
            _tilesDirty = true;
            _tiles2Dirty = true;
        }

        private static DepthStencilState GetCachedWallDepthState()
        {
            return _cachedWallDepthState ??= new DepthStencilState { DepthBufferEnable = true };
        }

        private static void PatchRenderWallsDepthState(ILContext il)
        {
            try
            {
                ConstructorInfo ctor = typeof(DepthStencilState).GetConstructor(Type.EmptyTypes);
                MethodInfo setDepthBufferEnable = typeof(DepthStencilState).GetProperty("DepthBufferEnable")?.GetSetMethod();
                if (ctor == null || setDepthBufferEnable == null)
                    return;

                var c = new ILCursor(il);
                if (c.TryGotoNext(MoveType.Before,
                    i => i.MatchNewobj(ctor),
                    i => i.MatchDup(),
                    i => i.MatchLdcI4(1),
                    i => i.MatchCallvirt(setDepthBufferEnable)))
                {
                    c.RemoveRange(4);
                    c.EmitDelegate<Func<DepthStencilState>>(GetCachedWallDepthState);
                    PatchedRenderWallsDepthState = true;
                }
            }
            catch
            {
                PatchedRenderWallsDepthState = false;
            }
        }

        private static List<GameInterfaceLayer> GetReusableInterfaceLayers(List<GameInterfaceLayer> source)
        {
            OptimizerConfig cfg = OptimizerConfig.Instance;
            if ((cfg != null && !cfg.EnableZeroAllocEngineHooks) || _inDrawInterface)
                return new List<GameInterfaceLayer>(source);

            _inDrawInterface = true;
            _reusableInterfaceLayers.Clear();
            _reusableInterfaceLayers.AddRange(source);
            return _reusableInterfaceLayers;
        }

        private static void PatchDrawInterfaceReuseList(ILContext il)
        {
            try
            {
                FieldInfo layersField = typeof(Main).GetField("_gameInterfaceLayers", BindingFlags.Instance | BindingFlags.NonPublic);
                ConstructorInfo listCtor = typeof(List<GameInterfaceLayer>).GetConstructor(new[] { typeof(IEnumerable<GameInterfaceLayer>) });
                MethodInfo replacement = typeof(MultiCoreRenderSystem).GetMethod(nameof(GetReusableInterfaceLayers), BindingFlags.Static | BindingFlags.NonPublic);
                if (layersField == null || listCtor == null || replacement == null)
                    return;

                var c = new ILCursor(il);
                if (c.TryGotoNext(MoveType.Before,
                    i => i.MatchLdfld(layersField),
                    i => i.MatchNewobj(listCtor)))
                {
                    c.Index++; // Point at newobj List<GameInterfaceLayer>(...)
                    c.Next.OpCode = OpCodes.Call;
                    c.Next.Operand = il.Import(replacement);
                }
            }
            catch { }
        }

        private static void HookDrawInterfaceGuard(On_Main.orig_DrawInterface orig, Main self, GameTime gameTime)
        {
            try
            {
                orig(self, gameTime);
            }
            finally
            {
                _inDrawInterface = false;
            }
        }

        private static IEnumerable<Player> FilterPotionOfReturnPlayers(IEnumerable<Player> source, Func<Player, bool> fallbackPredicate)
        {
            OptimizerConfig cfg = OptimizerConfig.Instance;
            if (cfg != null && !cfg.EnableZeroAllocEngineHooks)
                return System.Linq.Enumerable.Where(source, fallbackPredicate);

            if (source is List<Player> list)
            {
                int count = list.Count;
                _potionReturnScratch.Clear();
                for (int i = 0; i < count; i++)
                {
                    Player p = list[i];
                    if (p != null && p.PotionOfReturnOriginalUsePosition.HasValue)
                        _potionReturnScratch.Add(p);
                }

                return _potionReturnScratch.Count > 0 ? _potionReturnScratch : EmptyPlayerEnumerable.Instance;
            }

            return System.Linq.Enumerable.Where(source, fallbackPredicate);
        }

        private static void PatchDrawPlayersLinq(ILContext il)
        {
            try
            {
                MethodInfo replacement = typeof(MultiCoreRenderSystem).GetMethod(nameof(FilterPotionOfReturnPlayers), BindingFlags.Static | BindingFlags.NonPublic);
                if (replacement == null)
                    return;

                var c = new ILCursor(il);
                if (c.TryGotoNext(MoveType.Before,
                    i => i.OpCode == OpCodes.Call &&
                         i.Operand is MethodReference mr &&
                         mr.Name == "Where" &&
                         mr.Parameters.Count == 2 &&
                         mr.DeclaringType != null &&
                         mr.DeclaringType.Name == "Enumerable"))
                {
                    // Replace Operand in-place so brtrue.s labels jumping from the cached lambda null-check remain valid
                    c.Next.Operand = il.Import(replacement);
                }
            }
            catch { }
        }

        private static void HookLightTiles(On_Lighting.orig_LightTiles orig, int firstX, int lastX, int firstY, int lastY)
        {
            OptimizerConfig cfg = OptimizerConfig.Instance;
            if (cfg != null && cfg.EnablePartialFrameRenderCaching &&
                _inDoDraw && _isSameTickDrawFrame && _hasRunLightTiles &&
                !_renderNowThisFrame && Main.renderCount != 99 &&
                Lighting.UsingNewLighting &&
                !Main.gameMenu && !Main.drawToScreen && !Main.LightingEveryFrame)
            {
                Vector2 camPos = Main.Camera.UnscaledPosition;
                if (Vector2.DistanceSquared(camPos, _lastLightTilesCamPos) <= 48f * 48f)
                {
                    Main.render = true;
                    _savedRtPassesAccum++;
                    return;
                }
            }

            _hasRunLightTiles = true;
            _lastLightTilesCamPos = Main.Camera.UnscaledPosition;
            orig(firstX, lastX, firstY, lastY);
        }

        private static bool HookGetNextMapDraw(On_WorldSections.orig_GetNextMapDraw orig, WorldSections self, Vector2 playerPos, out int x, out int y)
        {
            OptimizerConfig cfg = OptimizerConfig.Instance;
            if (cfg != null && cfg.EnablePartialFrameRenderCaching &&
                _inDoDraw && _isSameTickDrawFrame &&
                !Main.loadMap && !Main.mapFullscreen && !Main.gameMenu)
            {
                x = 0;
                y = 0;
                _savedRtPassesAccum++;
                return false;
            }

            return orig(self, playerPos, out x, out y);
        }

        private static void HookSquareTileFrame(On_WorldGen.orig_SquareTileFrame orig, int i, int j, bool resetFrame)
        {
            orig(i, j, resetFrame);
            if (!Main.dedServ && WorldGen.InWorld(i, j, 1) && IsTileNearVisibleScreen(i, j))
            {
                if (Main.tile[i, j].WallType > 0)
                    _wallsDirty = true;
                _waterDirty = true;
                _tilesDirty = true;
                _tiles2Dirty = true;
            }
        }

        private static void HookSquareWallFrame(On_WorldGen.orig_SquareWallFrame orig, int i, int j, bool resetFrame)
        {
            orig(i, j, resetFrame);
            if (!Main.dedServ && WorldGen.InWorld(i, j, 1) && IsTileNearVisibleScreen(i, j))
            {
                _wallsDirty = true;
                _backgroundDirty = true;
            }
        }

        private static bool IsTileNearVisibleScreen(int i, int j)
        {
            float pad = Main.offScreenRange + 64f;
            float x = i * 16f;
            float y = j * 16f;
            return x >= Main.screenPosition.X - pad &&
                   x <= Main.screenPosition.X + Main.screenWidth + pad &&
                   y >= Main.screenPosition.Y - pad &&
                   y <= Main.screenPosition.Y + Main.screenHeight + pad;
        }

        private static void CheckGlobalRenderStateInvalidation()
        {
            int mode = (int)Lighting.Mode;
            if (Main.offScreenRange != _lastOffScreenRange ||
                mode != _lastLightMode ||
                Math.Abs(Main.gfxQuality - _lastGfxQuality) > 0.01f)
            {
                _lastOffScreenRange = Main.offScreenRange;
                _lastLightMode = mode;
                _lastGfxQuality = Main.gfxQuality;
                InvalidateAllTargets();
            }
        }

        private static bool CanSkipTargetRefresh(
            RenderTarget2D target,
            ref bool dirty,
            ref Vector2 lastPos,
            ref int skipCount,
            int maxSkipsWhenMoving,
            int maxSkipsWhenIdle)
        {
            OptimizerConfig cfg = OptimizerConfig.Instance;
            if (cfg == null || !cfg.EnableRenderTargetThrottling)
                return false;

            if (Main.gameMenu || Main.drawToScreen || Main.LightingEveryFrame)
                return false;

            if (target == null || target.IsDisposed || target.IsContentLost)
                return false;

            CheckGlobalRenderStateInvalidation();

            if (dirty)
                return false;

            Vector2 camPos = Main.Camera.UnscaledPosition;
            float distSq = Vector2.DistanceSquared(camPos, lastPos);
            float maxSafeMove = Math.Max(48f, Main.offScreenRange * 0.78f);
            if (distSq > maxSafeMove * maxSafeMove)
                return false;

            // On HighFPSSupport interpolated partial frames (no simulation tick occurred),
            // never redundantly rebuild static world/wall/water/background RTs.
            if (cfg.EnablePartialFrameRenderCaching && _inDoDraw && _isSameTickDrawFrame && !_renderNowThisFrame)
            {
                _savedRtPassesAccum++;
                return true;
            }

            int cap = distSq < 9f ? maxSkipsWhenIdle : maxSkipsWhenMoving;
            if (skipCount < cap)
            {
                skipCount++;
                _savedRtPassesAccum++;
                return true;
            }

            return false;
        }

        private static void HookRenderTiles(On_Main.orig_RenderTiles orig, Main self)
        {
            if (CanSkipTargetRefresh(self.tileTarget, ref _tilesDirty, ref _lastTilePos, ref _tileSkipCount, maxSkipsWhenMoving: 3, maxSkipsWhenIdle: 10))
                return;

            _tileSkipCount = 0;
            _tilesDirty = false;
            _lastTilePos = Main.Camera.UnscaledPosition;
            orig(self);
        }

        private static void HookRenderTiles2(On_Main.orig_RenderTiles2 orig, Main self)
        {
            if (CanSkipTargetRefresh(self.tile2Target, ref _tiles2Dirty, ref _lastTile2Pos, ref _tile2SkipCount, maxSkipsWhenMoving: 3, maxSkipsWhenIdle: 10))
                return;

            _tile2SkipCount = 0;
            _tiles2Dirty = false;
            _lastTile2Pos = Main.Camera.UnscaledPosition;
            orig(self);
        }

        private static void HookRenderWalls(On_Main.orig_RenderWalls orig, Main self)
        {
            if (CanSkipTargetRefresh(self.wallTarget, ref _wallsDirty, ref _lastWallPos, ref _wallSkipCount, maxSkipsWhenMoving: 5, maxSkipsWhenIdle: 20))
                return;

            _wallSkipCount = 0;
            _wallsDirty = false;
            _lastWallPos = Main.Camera.UnscaledPosition;
            orig(self);
        }

        private static void HookRenderBackground(On_Main.orig_RenderBackground orig, Main self)
        {
            if (CanSkipTargetRefresh(self.backgroundTarget, ref _backgroundDirty, ref _lastBgPos, ref _bgSkipCount, maxSkipsWhenMoving: 3, maxSkipsWhenIdle: 10))
                return;

            _bgSkipCount = 0;
            _backgroundDirty = false;
            _lastBgPos = Main.Camera.UnscaledPosition;
            orig(self);
        }

        private static void HookRenderWater(On_Main.orig_RenderWater orig, Main self)
        {
            if (CanSkipTargetRefresh(Main.waterTarget, ref _waterDirty, ref _lastWaterPos, ref _waterSkipCount, maxSkipsWhenMoving: 2, maxSkipsWhenIdle: 8))
                return;

            _waterSkipCount = 0;
            _waterDirty = false;
            _lastWaterPos = Main.Camera.UnscaledPosition;
            orig(self);
        }

        private static void HookDoUpdate(On_Main.orig_DoUpdate orig, Main self, ref GameTime gameTime)
        {
            FrameProfilerSystem.ClearWorldUpdateExecuted();
            _updateSw.Restart();
            orig(self, ref gameTime);
            _updateSw.Stop();

            // Ignore HighFPSSupport partial-tick no-op passes (<0.05ms skips) so SmoothedUpdateMs reflects real tick cost.
            if (FrameProfilerSystem.ConsumeWorldUpdateExecuted() || Main.gameMenu)
            {
                double ms = _updateSw.Elapsed.TotalMilliseconds;
                _updateMsSmoothed = _updateMsSmoothed <= 0.001 ? ms : (_updateMsSmoothed * 0.88 + ms * 0.12);
            }
        }

        private static void HookDoDraw(On_Main.orig_DoDraw orig, Main self, GameTime gameTime)
        {
            FrameProfilerSystem.BeginDrawFrame();
            ModpackCompatHooksSystem.BeginDrawFrame();

            _isSameTickDrawFrame = !Main.gameMenu && Main.GameUpdateCount == _lastDrawUpdateCount;
            _renderNowThisFrame = Main.renderNow;
            _inDoDraw = true;

            _drawSw.Restart();
            try
            {
                orig(self, gameTime);
            }
            finally
            {
                _drawSw.Stop();
                _inDoDraw = false;
                _lastDrawUpdateCount = Main.GameUpdateCount;
            }

            double ms = _drawSw.Elapsed.TotalMilliseconds;
            _lastRawDrawMs = ms;
            _drawMsSmoothed = _drawMsSmoothed <= 0.001 ? ms : (_drawMsSmoothed * 0.88 + ms * 0.12);
            FrameProfilerSystem.OnDrawFrameCompleted(ms);

            _secFrameCounter++;
            long now = Stopwatch.GetTimestamp();
            double elapsedSec = (double)(now - _lastRateTimestamp) / Stopwatch.Frequency;
            if (elapsedSec >= 1.0)
            {
                int total = _savedRtPassesAccum + ModpackCompatHooksSystem.DrainSavedPasses();
                _savedRtPassesPerSec = (int)Math.Round(total / elapsedSec);
                _savedRtPassesAccum = 0;
                _secFrameCounter = 0;
                _lastRateTimestamp = now;
            }
        }
    }
}
