using System;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.Xna.Framework;
using ReLogic.Threading;
using Terraria;
using Terraria.Graphics.Light;
using Terraria.ModLoader;
using Terraria.Utilities;

namespace ModpackOptimizer.Systems
{
    /// <summary>
    /// Replaces ReLogic.Threading.FastParallel's per-call CountdownEvent + RangeTask + ThreadPool
    /// allocations with a persistent spin-plus-event worker pool, provides dynamic work-stealing
    /// parallel dispatch, and eliminates per-frame delegate/closure/ThreadPool allocations in
    /// LightMap.BlurPass, LightingEngine.ExportToMiniMap, and HighFPSSupport.LightScanOptimization.
    /// </summary>
    public class ParallelEngineSystem : ModSystem
    {
        private delegate void OrigFastParallelFor(int fromInclusive, int toExclusive, ParallelForAction callback, object context);
        private delegate void OrigLightMapBlurPass(LightMap self);
        private delegate void OrigBlurLine(LightMap self, int startIndex, int endIndex, int stride);
        private delegate void OrigExportToMiniMap(LightingEngine self);
        private delegate void OrigHighFpsLightScanExport(object self, On_TileLightScanner.orig_ExportTo orig, TileLightScanner scanner, Rectangle area, LightMap outputMap, TileLightScannerOptions options);
        private delegate void HighFpsGetLightAndMaskDelegate(object instance, TileLightScanner self, int x, int y, ref Tile tile, ref Vector3 outputColor, ref LightMaskMode mask, ref FastRandom localRandom);

        private sealed class MiniMapExportContext
        {
            public LightMap ActiveMap;
            public int AreaOffsetX;
            public int AreaOffsetY;
            public int Top;
            public int Bottom;
        }

        private sealed class LightScanContext
        {
            public object Opt;
            public TileLightScanner Scanner;
            public Vector3[] Colors;
            public LightMaskMode[] Masks;
            public int AreaX;
            public int AreaY;
            public int MapHeight;
            public int ClampedLeft;
            public int ClampedRight;
            public int ClampedTop;
            public int ClampedBottom;
        }

        [ThreadStatic]
        private static bool _isWorkerThread;

        private static readonly int WorkerCount = Math.Clamp(Environment.ProcessorCount - 1, 1, 31);

        private static Thread[] _workers;
        private static AutoResetEvent[] _wakeEvents;
        private static long[] _workerAssignedGen;
        private static int[] _workerInsideSignal;
        private static ManualResetEventSlim[] _doneEvents;

        private static int _poolBusy;
        private static long _generation;
        private static volatile bool _shutdown;
        private static volatile bool _poolReady;

        // Current parallel job state (contiguous or work-stealing)
        private static ParallelForAction _currentCallback;
        private static bool _useWorkStealing;
        private static object _currentContext;
        private static int _fromInclusive;
        private static int _toExclusive;
        private static int _activeWorkers;
        private static int _remainingWorkers;
        private static int _stealCursor;
        private static int _stealEnd;
        private static int _stealChunkSize;
        private static Exception _workerException;

        // Zero-alloc cached delegates & reflection accessors for LightMap / LightingEngine / HighFPSSupport
        private static OrigBlurLine _blurLine;
        private static Func<LightingEngine, LightMap> _getActiveLightMap;
        private static Func<LightingEngine, Rectangle> _getActiveProcessedArea;
        private static Func<LightMap, Vector3[]> _getLightMapColors;
        private static Func<LightMap, LightMaskMode[]> _getLightMapMask;
        private static Action<TileLightScanner, bool> _setDrawInvisibleWalls;
        private static HighFpsGetLightAndMaskDelegate _callHighFpsGetLightAndMask;

        private static readonly ParallelForAction _blurVertAction = BlurVerticalCallback;
        private static readonly ParallelForAction _blurHorizAction = BlurHorizontalCallback;
        private static readonly ParallelForAction _miniMapAction = ExportMiniMapCallback;
        private static readonly ParallelForAction _lightScanAction = HighFpsLightScanCallback;
        private static readonly MiniMapExportContext _miniMapCtx = new MiniMapExportContext();
        private static readonly LightScanContext _lightScanCtx = new LightScanContext();

        // Per-frame telemetry
        private static int _frameParallelCalls;
        private static Vector2 _lastMiniMapExportCamPos;
        private static uint _lastMiniMapExportTick = uint.MaxValue;
        public static int LastFrameParallelCalls { get; private set; }
        public static int TotalWorkerThreads => _poolReady ? WorkerCount : 0;

        public override bool IsLoadingEnabled(Mod mod) => !Main.dedServ;

        public override void Load()
        {
            if (Main.dedServ)
                return;

            InitializePool();

            MethodInfo forMethod = typeof(FastParallel).GetMethod(
                "For",
                BindingFlags.Public | BindingFlags.Static,
                null,
                new[] { typeof(int), typeof(int), typeof(ParallelForAction), typeof(object) },
                null
            );

            if (forMethod != null)
            {
                MonoModHooks.Add(forMethod, (OrigFastParallelFor orig, int fromInclusive, int toExclusive, ParallelForAction callback, object context) =>
                {
                    DispatchFromHook(orig, fromInclusive, toExclusive, callback, context);
                });
            }

            bool hasNitrate = ModLoader.TryGetMod("Nitrate", out Mod nitrate) && nitrate.Code != null;
            if (hasNitrate)
            {
                try
                {
                    Type fasterType = nitrate.Code.GetType("Nitrate.API.Threading.FasterParallel");
                    MethodInfo fasterFor = fasterType?.GetMethod(
                        "For",
                        BindingFlags.Public | BindingFlags.Static,
                        null,
                        new[] { typeof(int), typeof(int), typeof(ParallelForAction), typeof(object) },
                        null
                    );
                    if (fasterFor != null)
                    {
                        MonoModHooks.Add(fasterFor, (OrigFastParallelFor orig, int fromInclusive, int toExclusive, ParallelForAction callback, object context) =>
                        {
                            DispatchFromHook(orig, fromInclusive, toExclusive, callback, context);
                        });
                    }
                }
                catch { }
            }
            else
            {
                TryHookZeroAllocLighting();
            }

            if (ModLoader.TryGetMod("HighFPSSupport", out Mod highFps) && highFps.Code != null)
            {
                TryHookHighFpsLightScan(highFps.Code);
            }
        }

        private static void TryHookZeroAllocLighting()
        {
            try
            {
                MethodInfo blurLineMi = typeof(LightMap).GetMethod("BlurLine", BindingFlags.Instance | BindingFlags.NonPublic);
                MethodInfo blurPassMi = typeof(LightMap).GetMethod("BlurPass", BindingFlags.Instance | BindingFlags.NonPublic);
                if (blurLineMi != null && blurPassMi != null)
                {
                    _blurLine = blurLineMi.CreateDelegate<OrigBlurLine>();
                    MonoModHooks.Add(blurPassMi, (OrigLightMapBlurPass orig, LightMap self) =>
                    {
                        OptimizerConfig cfg = OptimizerConfig.Instance ?? ModContent.GetInstance<OptimizerConfig>();
                        if (cfg == null || !cfg.EnablePersistentParallelPool || !cfg.EnableZeroAllocEngineHooks || _blurLine == null)
                        {
                            orig(self);
                            return;
                        }

                        if (cfg.EnableWorkStealingParallel)
                        {
                            ForWorkStealing(0, self.Width, 12, _blurVertAction, self);
                            ForWorkStealing(0, self.Height, 12, _blurHorizAction, self);
                        }
                        else
                        {
                            DispatchContiguous(0, self.Width, _blurVertAction, self);
                            DispatchContiguous(0, self.Height, _blurHorizAction, self);
                        }
                    });
                }

                FieldInfo activeMapField = typeof(LightingEngine).GetField("_activeLightMap", BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo activeAreaField = typeof(LightingEngine).GetField("_activeProcessedArea", BindingFlags.Instance | BindingFlags.NonPublic);
                MethodInfo exportMiniMapMi = typeof(LightingEngine).GetMethod("ExportToMiniMap", BindingFlags.Instance | BindingFlags.NonPublic);
                if (activeMapField != null && activeAreaField != null && exportMiniMapMi != null)
                {
                    _getActiveLightMap = CompileFieldGetter<LightingEngine, LightMap>(activeMapField, "GetActiveLightMap");
                    _getActiveProcessedArea = CompileFieldGetter<LightingEngine, Rectangle>(activeAreaField, "GetActiveProcessedArea");
                    MonoModHooks.Add(exportMiniMapMi, (OrigExportToMiniMap orig, LightingEngine self) =>
                    {
                        OptimizerConfig cfg = OptimizerConfig.Instance ?? ModContent.GetInstance<OptimizerConfig>();
                        if (cfg == null || !cfg.EnablePersistentParallelPool || !cfg.EnableZeroAllocEngineHooks ||
                            _getActiveLightMap == null || _getActiveProcessedArea == null)
                        {
                            orig(self);
                            return;
                        }

                        if (!Main.mapEnabled)
                            return;

                        if (!Main.mapFullscreen && !Main.loadMap && _lastMiniMapExportTick != uint.MaxValue &&
                            unchecked(Main.GameUpdateCount - _lastMiniMapExportTick) < 12u &&
                            Vector2.DistanceSquared(Main.Camera.UnscaledPosition, _lastMiniMapExportCamPos) <= 16f * 16f)
                        {
                            return;
                        }
                        _lastMiniMapExportTick = Main.GameUpdateCount;
                        _lastMiniMapExportCamPos = Main.Camera.UnscaledPosition;

                        Rectangle activeArea = _getActiveProcessedArea(self);
                        if (activeArea.Width <= 0 || activeArea.Height <= 0)
                            return;

                        LightMap activeMap = _getActiveLightMap(self);
                        if (activeMap == null)
                            return;

                        Rectangle area = new Rectangle(activeArea.X + 28, activeArea.Y + 28, activeArea.Width - 56, activeArea.Height - 56);
                        Rectangle worldBounds = new Rectangle(0, 0, Main.maxTilesX, Main.maxTilesY);
                        worldBounds.Inflate(-40, -40);
                        area = Rectangle.Intersect(area, worldBounds);
                        if (area.Width <= 0 || area.Height <= 0)
                            return;

                        Main.mapMinX = area.Left;
                        Main.mapMinY = area.Top;
                        Main.mapMaxX = area.Right;
                        Main.mapMaxY = area.Bottom;

                        _miniMapCtx.ActiveMap = activeMap;
                        _miniMapCtx.AreaOffsetX = activeArea.X;
                        _miniMapCtx.AreaOffsetY = activeArea.Y;
                        _miniMapCtx.Top = area.Top;
                        _miniMapCtx.Bottom = area.Bottom;

                        if (cfg.EnableWorkStealingParallel && area.Width >= 24)
                            ForWorkStealing(area.Left, area.Right, 12, _miniMapAction, _miniMapCtx);
                        else
                            DispatchContiguous(area.Left, area.Right, _miniMapAction, _miniMapCtx);

                        _miniMapCtx.ActiveMap = null;
                        Main.updateMap = true;
                    });
                }
            }
            catch { }
        }

        private static void TryHookHighFpsLightScan(Assembly highFpsAsm)
        {
            try
            {
                Type lightScanType = highFpsAsm.GetType("HighFPSSupport.Optimizations.LightScanOptimization");
                if (lightScanType == null)
                    return;

                MethodInfo onExportToMi = lightScanType.GetMethod("OnExportTo", BindingFlags.Instance | BindingFlags.NonPublic);
                MethodInfo getLightAndMaskMi = lightScanType.GetMethod("GetLightAndMaskMode", BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo drawInvisField = typeof(TileLightScanner).GetField("_drawInvisibleWalls", BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo colorsField = typeof(LightMap).GetField("_colors", BindingFlags.Instance | BindingFlags.NonPublic);
                FieldInfo maskField = typeof(LightMap).GetField("_mask", BindingFlags.Instance | BindingFlags.NonPublic);

                if (onExportToMi == null || getLightAndMaskMi == null || drawInvisField == null || colorsField == null || maskField == null)
                    return;

                _getLightMapColors = CompileFieldGetter<LightMap, Vector3[]>(colorsField, "GetLightMapColors");
                _getLightMapMask = CompileFieldGetter<LightMap, LightMaskMode[]>(maskField, "GetLightMapMask");
                _setDrawInvisibleWalls = CompileFieldSetter<TileLightScanner, bool>(drawInvisField, "SetDrawInvisWalls");
                _callHighFpsGetLightAndMask = CompileHighFpsGetLightAndMask(lightScanType, getLightAndMaskMi);

                if (_getLightMapColors == null || _getLightMapMask == null || _setDrawInvisibleWalls == null || _callHighFpsGetLightAndMask == null)
                    return;

                MonoModHooks.Add(onExportToMi, (OrigHighFpsLightScanExport orig, object self, On_TileLightScanner.orig_ExportTo innerOrig, TileLightScanner scanner, Rectangle area, LightMap outputMap, TileLightScannerOptions options) =>
                {
                    OptimizerConfig cfg = OptimizerConfig.Instance ?? ModContent.GetInstance<OptimizerConfig>();
                    if (cfg == null || !cfg.EnablePersistentParallelPool || !cfg.EnableZeroAllocEngineHooks)
                    {
                        orig(self, innerOrig, scanner, area, outputMap, options);
                        return;
                    }

                    _setDrawInvisibleWalls(scanner, options.DrawInvisibleWalls);
                    Rectangle clampedArea = Rectangle.Intersect(area, new Rectangle(1, 1, Main.maxTilesX - 1, Main.maxTilesY - 1));
                    if (clampedArea.Width <= 0 || clampedArea.Height < 0)
                        return;

                    Vector3[] colors = _getLightMapColors(outputMap);
                    LightMaskMode[] masks = _getLightMapMask(outputMap);
                    if (colors == null || masks == null)
                    {
                        orig(self, innerOrig, scanner, area, outputMap, options);
                        return;
                    }

                    int mapHeight = outputMap.Height;
                    int safeBottom = Math.Min(clampedArea.Bottom, area.Y + mapHeight - 1);
                    if (clampedArea.Top > safeBottom)
                        return;

                    _lightScanCtx.Opt = self;
                    _lightScanCtx.Scanner = scanner;
                    _lightScanCtx.Colors = colors;
                    _lightScanCtx.Masks = masks;
                    _lightScanCtx.AreaX = area.X;
                    _lightScanCtx.AreaY = area.Y;
                    _lightScanCtx.MapHeight = mapHeight;
                    _lightScanCtx.ClampedLeft = clampedArea.Left;
                    _lightScanCtx.ClampedRight = clampedArea.Right;
                    _lightScanCtx.ClampedTop = clampedArea.Top;
                    _lightScanCtx.ClampedBottom = safeBottom;

                    int chunkStart = clampedArea.Left >> 2;
                    int chunkEnd = (clampedArea.Right >> 2) + 1;

                    if (cfg.EnableWorkStealingParallel && (chunkEnd - chunkStart) >= 6)
                        ForWorkStealing(chunkStart, chunkEnd, 2, _lightScanAction, _lightScanCtx);
                    else
                        DispatchContiguous(chunkStart, chunkEnd, _lightScanAction, _lightScanCtx);

                    _lightScanCtx.Opt = null;
                    _lightScanCtx.Scanner = null;
                    _lightScanCtx.Colors = null;
                    _lightScanCtx.Masks = null;
                });
            }
            catch { }
        }

        private static Func<TTarget, TField> CompileFieldGetter<TTarget, TField>(FieldInfo field, string name)
        {
            var dm = new DynamicMethod(name, typeof(TField), new[] { typeof(TTarget) }, typeof(ParallelEngineSystem), true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldfld, field);
            il.Emit(OpCodes.Ret);
            return dm.CreateDelegate<Func<TTarget, TField>>();
        }

        private static Action<TTarget, TField> CompileFieldSetter<TTarget, TField>(FieldInfo field, string name)
        {
            var dm = new DynamicMethod(name, typeof(void), new[] { typeof(TTarget), typeof(TField) }, typeof(ParallelEngineSystem), true);
            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stfld, field);
            il.Emit(OpCodes.Ret);
            return dm.CreateDelegate<Action<TTarget, TField>>();
        }

        private static HighFpsGetLightAndMaskDelegate CompileHighFpsGetLightAndMask(Type lightScanType, MethodInfo targetMethod)
        {
            var dm = new DynamicMethod(
                "CallHighFpsGetLightAndMask",
                typeof(void),
                new[]
                {
                    typeof(object),
                    typeof(TileLightScanner),
                    typeof(int),
                    typeof(int),
                    typeof(Tile).MakeByRefType(),
                    typeof(Vector3).MakeByRefType(),
                    typeof(LightMaskMode).MakeByRefType(),
                    typeof(FastRandom).MakeByRefType()
                },
                lightScanType,
                true);

            ILGenerator il = dm.GetILGenerator();
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Castclass, lightScanType);
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldarg_S, (byte)4);
            il.Emit(OpCodes.Ldarg_S, (byte)5);
            il.Emit(OpCodes.Ldarg_S, (byte)6);
            il.Emit(OpCodes.Ldarg_S, (byte)7);
            il.Emit(OpCodes.Call, targetMethod);
            il.Emit(OpCodes.Ret);
            return dm.CreateDelegate<HighFpsGetLightAndMaskDelegate>();
        }

        private static void BlurVerticalCallback(int start, int end, object context)
        {
            LightMap map = (LightMap)context;
            OrigBlurLine blurLine = _blurLine;
            int height = map.Height;
            int pad = map.NonVisiblePadding;
            int end1 = height - 1 - pad;
            int start2 = height - 1;
            for (int j = start; j < end; j++)
            {
                int colBase = j * height;
                blurLine(map, colBase, colBase + end1, 1);
                blurLine(map, colBase + start2, colBase + pad, -1);
            }
        }

        private static void BlurHorizontalCallback(int start, int end, object context)
        {
            LightMap map = (LightMap)context;
            OrigBlurLine blurLine = _blurLine;
            int height = map.Height;
            int width = map.Width;
            int pad = map.NonVisiblePadding;
            int end1 = (width - 1 - pad) * height;
            int start2 = (width - 1) * height;
            int padOffset = pad * height;
            for (int i = start; i < end; i++)
            {
                blurLine(map, i, end1 + i, height);
                blurLine(map, start2 + i, padOffset + i, -height);
            }
        }

        private static void ExportMiniMapCallback(int start, int end, object context)
        {
            MiniMapExportContext ctx = (MiniMapExportContext)context;
            LightMap map = ctx.ActiveMap;
            int offX = ctx.AreaOffsetX;
            int offY = ctx.AreaOffsetY;
            int top = ctx.Top;
            int bottom = ctx.Bottom;

            for (int i = start; i < end; i++)
            {
                int mapX = i - offX;
                for (int j = top; j < bottom; j++)
                {
                    Vector3 color = map[mapX, j - offY];
                    float max = Math.Max(Math.Max(color.X, color.Y), color.Z);
                    byte light = (byte)Math.Min(255, (int)(max * 255f));
                    Main.Map.UpdateLighting(i, j, light);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveOptimization)]
        private static void HighFpsLightScanCallback(int start, int end, object context)
        {
            LightScanContext ctx = (LightScanContext)context;
            HighFpsGetLightAndMaskDelegate getLight = _callHighFpsGetLightAndMask;
            object opt = ctx.Opt;
            TileLightScanner scanner = ctx.Scanner;
            Vector3[] colors = ctx.Colors;
            LightMaskMode[] masks = ctx.Masks;
            int areaX = ctx.AreaX;
            int areaY = ctx.AreaY;
            int mapHeight = ctx.MapHeight;
            int clampedLeft = ctx.ClampedLeft;
            int clampedRight = ctx.ClampedRight;
            int top = ctx.ClampedTop;
            int bottom = ctx.ClampedBottom;
            int yBaseOffset = top - areaY;

            for (int chunkIndex = start; chunkIndex < end; chunkIndex++)
            {
                int colStart = Math.Max(chunkIndex << 2, clampedLeft);
                int colEnd = Math.Min((chunkIndex + 1) << 2, clampedRight);
                for (int i = colStart; i < colEnd; i++)
                {
                    FastRandom localRandom = default;
                    int idx = (i - areaX) * mapHeight + yBaseOffset;
                    Tile tile = Main.tile[i, top];
                    for (int j = top; j <= bottom; j++)
                    {
                        getLight(opt, scanner, i, j, ref tile, ref colors[idx], ref masks[idx], ref localRandom);
                        Unsafe.As<Tile, uint>(ref tile)++;
                        idx++;
                    }
                }
            }
        }

        private static void DispatchFromHook(OrigFastParallelFor orig, int fromInclusive, int toExclusive, ParallelForAction callback, object context)
        {
            OptimizerConfig cfg = OptimizerConfig.Instance ?? ModContent.GetInstance<OptimizerConfig>();
            if (cfg == null || !cfg.EnablePersistentParallelPool)
            {
                orig(fromInclusive, toExclusive, callback, context);
                return;
            }

            if (cfg.EnableWorkStealingParallel && (toExclusive - fromInclusive) >= 24)
            {
                int chunk = Math.Clamp((toExclusive - fromInclusive) / (WorkerCount * 4), 2, 16);
                ForWorkStealing(fromInclusive, toExclusive, chunk, callback, context);
            }
            else
            {
                DispatchContiguous(fromInclusive, toExclusive, callback, context);
            }
        }

        public override void Unload()
        {
            ShutdownPool();

            _blurLine = null;
            _getActiveLightMap = null;
            _getActiveProcessedArea = null;
            _getLightMapColors = null;
            _getLightMapMask = null;
            _setDrawInvisibleWalls = null;
            _callHighFpsGetLightAndMask = null;

            _miniMapCtx.ActiveMap = null;
            _lastMiniMapExportTick = uint.MaxValue;
            _lightScanCtx.Opt = null;
            _lightScanCtx.Scanner = null;
            _lightScanCtx.Colors = null;
            _lightScanCtx.Masks = null;
        }

        public override void PostUpdateEverything()
        {
            LastFrameParallelCalls = Interlocked.Exchange(ref _frameParallelCalls, 0);
            if (!Main.dedServ && (Main.GameUpdateCount & 63) == 0)
            {
                OptimizerConfig cfg = OptimizerConfig.Instance ?? ModContent.GetInstance<OptimizerConfig>();
                if (cfg != null)
                    SyncWorkerPriorities(cfg.BoostMainThreadPriority);
            }
        }

        private static void InitializePool()
        {
            if (_poolReady)
                return;

            _shutdown = false;
            _generation = 0;
            _workers = new Thread[WorkerCount];
            _wakeEvents = new AutoResetEvent[WorkerCount];
            _workerAssignedGen = new long[WorkerCount];
            _workerInsideSignal = new int[WorkerCount];
            _doneEvents = new[] { new ManualResetEventSlim(false), new ManualResetEventSlim(false) };

            for (int i = 0; i < WorkerCount; i++)
            {
                _wakeEvents[i] = new AutoResetEvent(false);
                int workerIndex = i;
                var t = new Thread(() => WorkerLoop(workerIndex))
                {
                    Name = $"ModpackOpt-Worker-{i}",
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal
                };
                _workers[i] = t;
                t.Start();
            }

            _poolReady = true;
        }

        private static void ShutdownPool()
        {
            if (!_poolReady)
                return;

            _shutdown = true;
            if (_wakeEvents != null)
            {
                for (int i = 0; i < _wakeEvents.Length; i++)
                {
                    try { _wakeEvents[i]?.Set(); } catch { }
                }
            }

            if (_workers != null)
            {
                for (int i = 0; i < _workers.Length; i++)
                {
                    try { _workers[i]?.Join(250); } catch { }
                }
            }

            if (_wakeEvents != null)
            {
                for (int i = 0; i < _wakeEvents.Length; i++)
                {
                    try { _wakeEvents[i]?.Dispose(); } catch { }
                }
            }

            if (_doneEvents != null)
            {
                for (int i = 0; i < _doneEvents.Length; i++)
                {
                    try { _doneEvents[i]?.Dispose(); } catch { }
                }
            }

            _workers = null;
            _wakeEvents = null;
            _workerAssignedGen = null;
            _workerInsideSignal = null;
            _doneEvents = null;
            _poolReady = false;
        }

        public static void SyncWorkerPriorities(bool highPriority)
        {
            if (!_poolReady || _workers == null)
                return;

            ThreadPriority target = highPriority ? ThreadPriority.AboveNormal : ThreadPriority.Normal;
            for (int i = 0; i < _workers.Length; i++)
            {
                try
                {
                    Thread t = _workers[i];
                    if (t != null && t.IsAlive && t.Priority != target)
                        t.Priority = target;
                }
                catch { }
            }
        }

        public static void DispatchContiguous(int fromInclusive, int toExclusive, ParallelForAction callback, object context = null)
        {
            if (callback == null || fromInclusive >= toExclusive)
                return;

            int count = toExclusive - fromInclusive;
            if (!_poolReady || FastParallel.ForceTasksOnCallingThread || _isWorkerThread || count < 2)
            {
                callback(fromInclusive, toExclusive, context);
                return;
            }

            if (Interlocked.CompareExchange(ref _poolBusy, 1, 0) != 0)
            {
                callback(fromInclusive, toExclusive, context);
                return;
            }

            try
            {
                int adaptiveCap = count >= 32 ? Math.Max(2, count / 12) : count;
                int totalThreads = Math.Min(WorkerCount + 1, adaptiveCap);
                int workersToUse = totalThreads - 1;
                if (workersToUse <= 0)
                {
                    callback(fromInclusive, toExclusive, context);
                    return;
                }

                Interlocked.Increment(ref _frameParallelCalls);

                int baseSize = count / totalThreads;
                int remainder = count % totalThreads;
                int mainCount = baseSize + (0 < remainder ? 1 : 0);
                int mainStart = fromInclusive;
                int mainEnd = mainStart + mainCount;

                long nextGen = _generation + 1;
                _generation = nextGen;
                ManualResetEventSlim doneEvent = _doneEvents[nextGen & 1];

                // Ensure any previous worker exiting Set() on this event slot is completely done before Reset()
                for (int w = 0; w < WorkerCount; w++)
                {
                    while (Volatile.Read(ref _workerInsideSignal[w]) != 0)
                        Thread.SpinWait(1);
                }

                doneEvent.Reset();
                _currentCallback = callback;
                _useWorkStealing = false;
                _currentContext = context;
                _fromInclusive = fromInclusive;
                _toExclusive = toExclusive;
                _activeWorkers = workersToUse;
                _remainingWorkers = workersToUse;
                _workerException = null;

                Thread.MemoryBarrier();

                for (int w = 0; w < workersToUse; w++)
                {
                    Volatile.Write(ref _workerAssignedGen[w], nextGen);
                    _wakeEvents[w].Set();
                }

                // Calling thread runs first slice
                try
                {
                    callback(mainStart, mainEnd, context);
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref _workerException, ex, null);
                }

                doneEvent.Wait();

                if (_workerException != null)
                    throw new AggregateException(_workerException);
            }
            finally
            {
                _currentCallback = null;
                _currentContext = null;
                Volatile.Write(ref _poolBusy, 0);
            }
        }

        /// <summary>
        /// Dynamic work-stealing parallel loop for unbalanced workloads (tiles/lighting/walls).
        /// </summary>
        public static void ForWorkStealing(int fromInclusive, int toExclusive, int chunkSize, ParallelForAction action, object context = null)
        {
            if (action == null || fromInclusive >= toExclusive)
                return;

            int count = toExclusive - fromInclusive;
            if (!_poolReady || FastParallel.ForceTasksOnCallingThread || _isWorkerThread || count <= chunkSize)
            {
                action(fromInclusive, toExclusive, context);
                return;
            }

            if (Interlocked.CompareExchange(ref _poolBusy, 1, 0) != 0)
            {
                action(fromInclusive, toExclusive, context);
                return;
            }

            try
            {
                int maxChunks = (count + chunkSize - 1) / chunkSize;
                int workersToUse = Math.Min(WorkerCount, Math.Max(0, maxChunks - 1));
                if (workersToUse <= 0)
                {
                    action(fromInclusive, toExclusive, context);
                    return;
                }

                Interlocked.Increment(ref _frameParallelCalls);

                long nextGen = _generation + 1;
                _generation = nextGen;
                ManualResetEventSlim doneEvent = _doneEvents[nextGen & 1];

                for (int w = 0; w < WorkerCount; w++)
                {
                    while (Volatile.Read(ref _workerInsideSignal[w]) != 0)
                        Thread.SpinWait(1);
                }

                doneEvent.Reset();
                _currentCallback = action;
                _useWorkStealing = true;
                _currentContext = context;
                _stealCursor = fromInclusive;
                _stealEnd = toExclusive;
                _stealChunkSize = chunkSize;
                _activeWorkers = workersToUse;
                _remainingWorkers = workersToUse;
                _workerException = null;

                Thread.MemoryBarrier();

                for (int w = 0; w < workersToUse; w++)
                {
                    Volatile.Write(ref _workerAssignedGen[w], nextGen);
                    _wakeEvents[w].Set();
                }

                try
                {
                    DrainStealQueue(action, context);
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref _workerException, ex, null);
                }

                doneEvent.Wait();

                if (_workerException != null)
                    throw new AggregateException(_workerException);
            }
            finally
            {
                _currentCallback = null;
                _currentContext = null;
                Volatile.Write(ref _poolBusy, 0);
            }
        }

        private static void DrainStealQueue(ParallelForAction action, object context)
        {
            int end = _stealEnd;
            int chunk = _stealChunkSize;
            while (true)
            {
                int nextEnd = Interlocked.Add(ref _stealCursor, chunk);
                int start = nextEnd - chunk;
                if (start >= end)
                    break;
                if (nextEnd > end)
                    nextEnd = end;
                action(start, nextEnd, context);
            }
        }

        private static void WorkerLoop(int workerIndex)
        {
            _isWorkerThread = true;
            long localGen = 0;
            AutoResetEvent wake = _wakeEvents[workerIndex];

            while (!_shutdown)
            {
                int spins = 0;
                long assigned;
                while ((assigned = Volatile.Read(ref _workerAssignedGen[workerIndex])) == localGen)
                {
                    if (_shutdown)
                        return;

                    if (spins < 80)
                    {
                        Thread.SpinWait(16);
                        spins++;
                    }
                    else
                    {
                        wake.WaitOne();
                        spins = 0;
                    }
                }

                localGen = assigned;
                if (_shutdown)
                    return;

                try
                {
                    ParallelForAction cb = _currentCallback;
                    object ctx = _currentContext;
                    if (cb != null)
                    {
                        if (_useWorkStealing)
                        {
                            DrainStealQueue(cb, ctx);
                        }
                        else
                        {
                            int from = _fromInclusive;
                            int to = _toExclusive;
                            int totalThreads = _activeWorkers + 1;
                            int count = to - from;
                            int baseSize = count / totalThreads;
                            int remainder = count % totalThreads;
                            int sliceIndex = workerIndex + 1; // Calling thread handles slice 0
                            int offset = sliceIndex * baseSize + Math.Min(sliceIndex, remainder);
                            int sliceLen = baseSize + (sliceIndex < remainder ? 1 : 0);
                            int sliceStart = from + offset;
                            int sliceEnd = sliceStart + sliceLen;
                            if (sliceStart < sliceEnd)
                                cb(sliceStart, sliceEnd, ctx);
                        }
                    }
                }
                catch (Exception ex)
                {
                    Interlocked.CompareExchange(ref _workerException, ex, null);
                }
                finally
                {
                    Volatile.Write(ref _workerInsideSignal[workerIndex], 1);
                    if (Interlocked.Decrement(ref _remainingWorkers) == 0)
                        _doneEvents[localGen & 1].Set();
                    Volatile.Write(ref _workerInsideSignal[workerIndex], 0);
                }
            }
        }
    }
}
