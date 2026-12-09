using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using ReLogic.Content;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.Graphics.Effects;
using Terraria.Graphics.Light;
using Terraria.ID;
using Terraria.ModLoader;

namespace ModpackOptimizer.Systems
{
    /// <summary>
    /// High-impact, non-invasive IL hooks targeting specific verified bottlenecks across the loaded modpack:
    /// - CalamityMod:
    ///   * PrimitivePixelationSystem, PixelationManager, MetaballManager, GeneralParticleHandler, ModLavaStyleSystem.
    /// - Luminance:
    ///   * PrimitivePixelationSystem: skip empty SwapToRenderTarget() clears + 4 unconditional full-screen draws/frame.
    /// - CalamityHunt:
    ///   * TileEdgeHighlight.CombineTileTargets: skip player redraw + 8,400 tile scan + RT clear when inactive.
    ///   * DarkSludge, ShakerSludgeMetaball, CosmosMetaball: skip RT captures & full-screen shaders when 0 projs/particles active.
    /// - CatalystMod:
    ///   * NebulaManager.DrawToTarget, NebulaLayer.DrawLayer, CatalystDetours.Main_DrawProjectiles: skip empty nebula shaders & 1001-proj scans.
    /// - SilkyUIFramework:
    ///   * BlurMakeSystem.KawaseBlur(RenderTarget2D): skip full-screen multi-pass blur when no blurred UI element is drawing.
    /// - WHummusMultiModBalancing & HomewardRagnarok:
    ///   * ProjectileSizeScaling array alloc elimination, GelGlovePro cache, Wrap_proj O(1) tracker.
    /// </summary>
    public class ModpackCompatHooksSystem : ModSystem
    {
        private static int _savedModPassesAccum;

        // Calamity: PrimitivePixelationSystem
        private static int _primNonEmptyMask;

        // Calamity: PixelationManager
        private static readonly string[] PixelTargetFieldNames =
        {
            "PixelTargets_BeforeAllTiles",
            "PixelTargets_BeforeSolidTiles",
            "PixelTargets_BeforeNPCs",
            "PixelTargets_AfterNPCs",
            "PixelTargets_BeforeProjectiles",
            "PixelTargets_AfterProjectiles",
            "PixelTargets_AfterPlayers",
            "PixelTargets_AfterDusts",
            "PixelTargets_AfterEverything"
        };
        private static Type _pixelManagerType;
        private static object[] _pixelTargetDicts;
        private static bool _pixelDictsBound;
        private static int _pixelManagerNonEmptyMask;

        // Calamity: GeneralParticleHandler
        private static Func<IList> _getActiveParticles;
        private static Func<object, int> _getParticleDrawLayer;

        // Calamity: ModLavaStyleSystem
        private static Func<bool> _getLavaInitialized;
        private static Func<bool> _getLavaTexturesReady;
        private static Func<float[]> _getLavaAlpha;
        private static Func<RenderTarget2D> _getLavaRT;
        private static Func<RenderTarget2D> _getLavaBlockRT;
        private static Func<RenderTarget2D> _getLavaSlopeRT;
        private static Func<RenderTarget2D> _getLavaWaterfallRT;
        private static RenderTarget2D _lastLavaRtRef;
        private static RenderTarget2D _lastLavaBlockRtRef;
        private static RenderTarget2D _lastLavaSlopeRtRef;
        private static RenderTarget2D _lastLavaWaterfallRtRef;
        private static float[] _lastLavaAlpha;
        private static bool _lavaCacheValid;

        // Luminance: PrimitivePixelationSystem
        private static readonly string[] LumTargetFieldNames =
        {
            "PixelationTarget_BeforeNPCs",
            "PixelationTarget_AfterNPCs",
            "PixelationTarget_BeforeProjectiles",
            "PixelationTarget_AfterProjectiles"
        };
        private static Type _lumPrimType;
        private static object[] _lumManagedTargets;
        private static Func<object, RenderTarget2D> _getLumRawTarget;
        private static bool _lumTargetsBound;
        private static int _lumNonEmptyMask;

        // CalamityHunt
        private static Func<object, bool> _getHuntEdgeActive;
        private static Func<object, float> _getHuntEdgeFade;
        private static Func<int> _getHuntGlobalParticlesCount;
        private static Func<int> _getHuntCosmosParticlesCount;
        private static Func<int> _getHuntSludgeParticlesCount;

        // CatalystMod
        private static Func<object, ICollection> _getCatalystNebParticles;
        private static Func<object, ICollection> _getCatalystNebSprites;
        private static Func<object, object> _getCatalystManagerLayer;
        private static object _catalystNebulaLayerInstance;
        private static int _catalystParticlePlayerIdx = -1;
        private static Func<ModPlayer, ICollection> _getCatalystFoamList;

        // SilkyUIFramework
        private static int _silkyBlurCooldown;
        private static Func<RenderTarget2D> _getSilkyBlurRT;
        private static uint _lastSilkyBlurTick = uint.MaxValue;

        // Calamity MultiVariantWall O(1) lookup
        private delegate void OrigCalMultiVariantWall(object self, Tile tile, ref Rectangle drawRect);
        private static Type _calMultiVariantWallType;
        private static bool[] _calIsMultiVariantWall;

        // SOTS glowing walls cached assets & low-fidelity fast path
        private delegate void OrigSotsDrawWallGlow(int wallType, int i, int j, SpriteBatch spriteBatch);
        private static Func<bool> _getSotsLowFidelity;
        private static Asset<Texture2D> _sotsAvaritianWallGlowAsset;
        private static Asset<Texture2D> _sotsGulaWallGlowAsset;

        // WHummusMultiModBalancing
        private static Type _sizeScalingType;
        private static bool[] _sizeScalingProjLookup;
        private static bool _sizeScalingLookupBuilt;
        private static ModProjectile _cachedGelGlovePro;
        private static bool _gelGloveLookupDone;

        // Tracked projectile IDs & per-tick presence bitmasks
        internal const int TrackWrapProj = 1 << 0;
        internal const int TrackDarkSludge = 1 << 1;
        internal const int TrackStellarBlackHole = 1 << 2;
        internal const int TrackCatalystRocks = 1 << 3;
        internal const int TrackCatalystNebulaBeam = 1 << 4;
        internal const int TrackInfernumPulseRing = 1 << 5;
        internal const int TrackInfernumCull = 1 << 6;
        internal const int TrackInfernumSpecialized = 1 << 7;
        internal const int TrackViridVanguard = 1 << 8;
        internal const int TrackCatalystPostDrawPlr = 1 << 9;
        internal const int TrackRagnarokWorm = 1 << 10;
        internal const int TrackInfernumAboveWater = 1 << 11;

        internal static int WrapProjType = -1;
        internal static int DarkSludgeType = -1;
        internal static int StellarBlackHoleType = -1;
        internal static int CatalystRocksType = -1;
        internal static int CatalystNebulaSpearType = -1;
        internal static int CatalystNovaBeamType = -1;
        internal static int ViridVanguardBladeType = -1;
        internal static int RagnarokScourgesWormType = -1;
        internal static int[] CatalystPostDrawFlamethrowerTypes = Array.Empty<int>();

        internal static Type InfernumPulseRingType;
        internal static Type InfernumCullDrawerType;
        internal static Type InfernumSpecializedType;
        internal static Type InfernumAboveWaterType;
        internal static int[] _projTrackMaskCache;

        // Nitrate ChunkCollection fix
        private static Action<object, int, int, int, int> _nitrateSafeRemoveChunks;
        private static readonly List<Point> _nitrateRemoveKeysBuffer = new List<Point>(32);

        // Calamity MiracleBlight & RendererManager caches
        private static Func<List<int>> _callGetMiracleParamExcluded;
        private static Func<List<int>> _callGetMiracleShaderExcluded;
        private static List<int> _cachedMiracleBlightExcludedNpcs;
        private static List<int> _cachedMiracleBlightShaderExcluded;
        private static Func<bool[]> _getDrawingMiracleBlight;
        private static int _miracleBlightRtDrawsThisFrame;
        private static Func<IList> _getCalRenderers;
        private static Func<object, int> _getCalRendererLayer;
        private static Func<object, bool> _getCalRendererShouldDraw;

        // Luminance filter / metaball fast checks (0 alloc)
        private static Func<bool> _lumAnyActiveFilter;
        private static Func<IList> _getLumMetaballTypes;
        private static Func<object, bool> _getLumMetaballShouldRender;

        // InfernumMode render-skip & Empress light caches
        private static Func<bool> _getInfernumBlurActive;
        private static Func<bool> _getInfernumFlashActive;
        private static Func<bool> _getInfernumBarActive;
        private static Func<bool> _getInfernumCelestialNotInSky;
        private static int _stolenCelestialProjType = -1;
        private static Vector2 _cachedStolenCenter;
        private static int _cachedStolenTimeLeft;
        private static bool _hasCachedStolenCelestial;
        private static int _infernumWyrmNpcType = -1;

        // ContinentOfJourney WeatherVisualOverlay caches
        private delegate void OrigPlayerDrawLayerDraw(object self, ref PlayerDrawSet drawInfo);
        private static Func<bool> _getCojDisableWeather;
        private static Func<float> _getCojWeatherAlpha;
        private static Func<Vector2> _getCojSunPos;
        private static Func<float> _getCojColdOpacity;
        private static Func<float> _getCojKnifeOpacity;
        private static Func<float> _getCojOxygenOpacity;
        private static Func<Texture2D> _getCojStarTexture;
        private static bool _cojSkiesBound;
        private static Func<float> _getCojClearOpacity;
        private static Func<float> _getCojHotOpacity;
        private static Func<float> _getCojTyphoonOpacity;
        private static Func<float> _getCojNuclearOpacity;
        private static Asset<Texture2D> _cojGiantLightAsset;
        private static Asset<Texture2D> _cojGreatBlastAsset;
        private static readonly Vector2[] _cojInnerStarOffsets = BuildCircleVectors(24, 256f);
        private static readonly float[] _cojInnerStarAngles = BuildCircleAngles(24);
        private static readonly Vector2[] _cojOuterStarDirs = BuildCircleVectors(20, 1f);
        private static readonly float[] _cojOuterStarAngles = BuildCircleAngles(20);

        // ImproveGame RenderTargetContentSystem zero-alloc cache
        private delegate void OrigImproveRtNewDrawFrame(object self, On_TimeLogger.orig_NewDrawFrame orig);
        private static Func<int> _getImproveUiThemeType;
        private static Func<int> _getImproveItemSlotTheme;
        private static Func<bool> _getImproveItemSlotReady;
        private static Func<List<ARenderTargetContentByRequest>> _getImproveStackTargets;

        // fgpt KeyNotFoundException guard
        private delegate void OrigModSystemPostUpdateInput(ModSystem self);
        private static Func<bool> _getInfernumShadowProjsExist;
        private static Func<ICollection> _getInfernumTopOfBlur;
        private static Func<ICollection> _getInfernumTopOfBlurAdd;
        private static Func<ICollection> _getInfernumAewEyesCache;
        private static Func<ICollection> _getInfernumCrystalCache;
        private static Func<ICollection> _getInfernumPortalCache;
        private static Action _callInfernumDefineCrystals;

        // CalamityPlayer draw & update fast-paths
        private static Mod _calamityMod;
        private static bool _calBackpackCacheBuilt;
        private static bool[] _calIsBackpackItem;
        private static Texture2D[] _calBackpackTexByItemId;
        private static int _calPhotovisceratorId = -1;
        private static Texture2D _calPlaguebringerTex;
        private static Func<ModPlayer, bool> _getCalPlaguebringerCarapace;
        private static Func<ModPlayer, IList> _getCalDodgeEffects;
        private static Func<ModPlayer, int> _getCalDemonAltarCooldown;
        private delegate bool CalModifyDrawInfoDelegate(ModPlayer self, ref PlayerDrawSet drawInfo);

        // Catalyst PostDrawPlayers particles
        private static Func<ICollection> _getCatalystPostDrawParticles;

        // ImproveGame PlayerUpdater & InfoAccessory zero-alloc caches
        private static Action<ModPlayer> _improveFastUpdateHasItemLists;
        private static Func<bool> _getImproveSuperVaultEnabled;
        private static int _improveDataPlayerIdx = -1;
        private static Func<ModPlayer, Item[]> _getImproveSuperVaultItems;

        // ThoriumMod BirdFeeder zero-alloc cache
        private static Func<ICollection<int>> _getThoriumBirdFeederItems;
        private static Func<ICollection<int>> _getThoriumBirdFeederTEs;
        private static HashSet<int> _cachedThoriumBirdFeederItems;
        private static HashSet<int> _cachedThoriumBirdFeederTEs;

        // ImproveGame blur & Daybreak item pre-renderer caches
        private static Func<bool> _getImproveBlurAvailable;
        private static Func<bool> _getImproveSingleBlur;
        private static Func<RenderTarget2D> _getImproveBlurRT;
        private static Action _callImproveWatchRT;
        private static Action<RenderTarget2D> _callImproveMakeKawaseWithRT;
        private static bool _improveCapturedThisFrame;
        private static int _improveBlurCooldown;
        private static uint _lastImproveBlurTick = uint.MaxValue;
        private static uint _lastItemPreRenderTick = uint.MaxValue;

        // Calamity LoopingTextureForeground & TilePingerSystem caches
        private static Func<object, bool> _getLoopingDoesThisShow;
        private static Func<object, float> _getLoopingIntensity;
        private static Action<object, float> _setLoopingIntensity;
        private static Type _nuclearTorrentType;
        private static Func<IList> _getNuclearRaindrops;
        private static Func<int> _getWulfrumPingTimer;
        private static Func<object> _getBurrowerPingInstance;
        private static Func<object, bool> _getBurrowerPingActive;
        private static Func<IDictionary> _getTilePingerSolidDict;
        private static Func<IDictionary> _getTilePingerNonSolidDict;
        private static Action _callTilePingerClear;

        // NoxusBoss (Wrath of the Gods) RT caches
        private static Mod _noxusMod;
        private static Func<IDictionary> _getNoxusFinalPlayerTargets;
        private static int _noxusPlayerPostFxTicks;
        private static int _noxusGenesisGrassTileType = -1;
        private static bool _genesisGrassVisible;
        private static bool _genesisGrassNeedsClear;
        private static Vector2 _lastGenesisScanPos;
        private static uint _lastGenesisScanTick = uint.MaxValue;

        internal static int _projSeenThisTickMask;
        internal static int _projWasActiveMask;

        public static int ActiveHooksCount { get; private set; }

        public static int DrainSavedPasses()
        {
            return Interlocked.Exchange(ref _savedModPassesAccum, 0);
        }

        internal static void BeginDrawFrame()
        {
            _miracleBlightRtDrawsThisFrame = 0;
        }

        public override void Load()
        {
            ActiveHooksCount = 0;

            if (!Main.dedServ)
            {
                if (ModLoader.TryGetMod("CalamityMod", out Mod calamity))
                    TryHookCalamityRenderSystems(calamity);

                if (ModLoader.TryGetMod("Luminance", out Mod luminance))
                    TryHookLuminanceRenderSystems(luminance.Code);

                if (ModLoader.TryGetMod("InfernumMode", out Mod infernum))
                    TryHookInfernumRenderSystems(infernum);

                if (ModLoader.TryGetMod("CalamityHunt", out Mod hunt))
                    TryHookCalamityHuntRenderSystems(hunt);

                if (ModLoader.TryGetMod("CatalystMod", out Mod catalyst))
                    TryHookCatalystRenderSystems(catalyst);

                if (ModLoader.TryGetMod("SilkyUIFramework", out Mod silky))
                    TryHookSilkyUIRenderSystems(silky.Code);

                if (ModLoader.TryGetMod("ImproveGame", out Mod improveGame))
                    TryHookImproveGameRenderSystems(improveGame);

                if (ModLoader.TryGetMod("Daybreak", out Mod daybreak))
                    TryHookDaybreakRenderSystems(daybreak.Code);

                if (ModLoader.TryGetMod("Nitrate", out Mod nitrate))
                    TryHookNitrateFixes(nitrate.Code);

                if (ModLoader.TryGetMod("WHummusMultiModBalancing", out Mod whummus))
                    TryHookWHummusClient(whummus.Code);

                if (ModLoader.TryGetMod("NoxusBoss", out Mod noxus))
                    TryHookNoxusBossRenderSystems(noxus);

                if (ModLoader.TryGetMod("RagnarokMod", out Mod ragnarok))
                    TryHookRagnarokRenderSystems(ragnarok);

                if (ModLoader.TryGetMod("ContinentOfJourney", out Mod cojClient))
                    TryHookContinentOfJourneyWeather(cojClient);

                if (ModLoader.TryGetMod("fgpt", out Mod fgpt))
                    TryHookFgptInputFix(fgpt.Code);

                if (ModLoader.TryGetMod("SOTS", out Mod sots))
                    TryHookSotsWallDraws(sots.Code);
            }

            if (ModLoader.TryGetMod("CalamityMod", out Mod calCommon))
                TryHookCalamityCommon(calCommon);

            if (ModLoader.TryGetMod("ImproveGame", out Mod impCommon))
                TryHookImproveGameCommon(impCommon);

            if (ModLoader.TryGetMod("ThoriumMod", out Mod thoriumCommon))
                TryHookThoriumCommon(thoriumCommon.Code);

            if (ModLoader.TryGetMod("WHummusMultiModBalancing", out Mod whummusCommon))
                TryHookWHummusCommon(whummusCommon.Code);

            if (ModLoader.TryGetMod("HomewardRagnarok", out Mod hr) &&
                ModLoader.TryGetMod("ContinentOfJourney", out Mod coj))
            {
                TryHookHomewardWrapDetection(hr.Code, coj);
            }
        }

        public override void Unload()
        {
            _primNonEmptyMask = 0;
            _pixelManagerType = null;
            _pixelTargetDicts = null;
            _pixelDictsBound = false;
            _pixelManagerNonEmptyMask = 0;

            _getActiveParticles = null;
            _getParticleDrawLayer = null;

            _getLavaInitialized = null;
            _getLavaTexturesReady = null;
            _getLavaAlpha = null;
            _getLavaRT = null;
            _getLavaBlockRT = null;
            _getLavaSlopeRT = null;
            _getLavaWaterfallRT = null;
            _lastLavaRtRef = null;
            _lastLavaBlockRtRef = null;
            _lastLavaSlopeRtRef = null;
            _lastLavaWaterfallRtRef = null;
            _lastLavaAlpha = null;
            _lavaCacheValid = false;

            _lumPrimType = null;
            _lumManagedTargets = null;
            _getLumRawTarget = null;
            _lumTargetsBound = false;
            _lumNonEmptyMask = 0;
            _lumAnyActiveFilter = null;
            _getLumMetaballTypes = null;
            _getLumMetaballShouldRender = null;

            _callGetMiracleParamExcluded = null;
            _callGetMiracleShaderExcluded = null;
            _cachedMiracleBlightExcludedNpcs = null;
            _cachedMiracleBlightShaderExcluded = null;
            _getDrawingMiracleBlight = null;
            _miracleBlightRtDrawsThisFrame = 0;
            _getCalRenderers = null;
            _getCalRendererLayer = null;
            _getCalRendererShouldDraw = null;

            InfernumPulseRingType = null;
            InfernumCullDrawerType = null;
            InfernumSpecializedType = null;
            InfernumAboveWaterType = null;
            _projTrackMaskCache = null;
            _getInfernumBlurActive = null;
            _getInfernumFlashActive = null;
            _getInfernumBarActive = null;
            _getInfernumCelestialNotInSky = null;
            _stolenCelestialProjType = -1;
            _hasCachedStolenCelestial = false;
            _infernumWyrmNpcType = -1;
            _getInfernumShadowProjsExist = null;
            _getInfernumTopOfBlur = null;
            _getInfernumTopOfBlurAdd = null;
            _getInfernumAewEyesCache = null;
            _getInfernumCrystalCache = null;
            _getInfernumPortalCache = null;
            _callInfernumDefineCrystals = null;

            _calamityMod = null;
            _calBackpackCacheBuilt = false;
            _calIsBackpackItem = null;
            _calBackpackTexByItemId = null;
            _calPhotovisceratorId = -1;
            _calPlaguebringerTex = null;
            _getCalPlaguebringerCarapace = null;
            _getCalDodgeEffects = null;
            _getCalDemonAltarCooldown = null;

            _getCatalystPostDrawParticles = null;
            CatalystPostDrawFlamethrowerTypes = Array.Empty<int>();

            _improveFastUpdateHasItemLists = null;
            _getImproveSuperVaultEnabled = null;
            _improveDataPlayerIdx = -1;
            _getImproveSuperVaultItems = null;

            _getThoriumBirdFeederItems = null;
            _getThoriumBirdFeederTEs = null;
            _cachedThoriumBirdFeederItems = null;
            _cachedThoriumBirdFeederTEs = null;

            ViridVanguardBladeType = -1;
            RagnarokScourgesWormType = -1;

            _nitrateSafeRemoveChunks = null;
            _nitrateRemoveKeysBuffer.Clear();

            _getImproveBlurAvailable = null;
            _getImproveSingleBlur = null;
            _getImproveBlurRT = null;
            _callImproveWatchRT = null;
            _callImproveMakeKawaseWithRT = null;
            _improveCapturedThisFrame = false;
            _improveBlurCooldown = 0;
            _lastImproveBlurTick = uint.MaxValue;
            _lastItemPreRenderTick = uint.MaxValue;

            _getHuntEdgeActive = null;
            _getHuntEdgeFade = null;
            _getHuntGlobalParticlesCount = null;
            _getHuntCosmosParticlesCount = null;
            _getHuntSludgeParticlesCount = null;

            _getCatalystNebParticles = null;
            _getCatalystNebSprites = null;
            _getCatalystManagerLayer = null;
            _catalystNebulaLayerInstance = null;
            _catalystParticlePlayerIdx = -1;
            _getCatalystFoamList = null;

            _silkyBlurCooldown = 0;
            _getSilkyBlurRT = null;
            _lastSilkyBlurTick = uint.MaxValue;
            _calMultiVariantWallType = null;
            _calIsMultiVariantWall = null;
            _getSotsLowFidelity = null;
            _sotsAvaritianWallGlowAsset = null;
            _sotsGulaWallGlowAsset = null;

            _getLoopingDoesThisShow = null;
            _getLoopingIntensity = null;
            _setLoopingIntensity = null;
            _nuclearTorrentType = null;
            _getNuclearRaindrops = null;
            _getWulfrumPingTimer = null;
            _getBurrowerPingInstance = null;
            _getBurrowerPingActive = null;
            _getTilePingerSolidDict = null;
            _getTilePingerNonSolidDict = null;
            _callTilePingerClear = null;

            _noxusMod = null;
            _getNoxusFinalPlayerTargets = null;
            _noxusPlayerPostFxTicks = 0;
            _noxusGenesisGrassTileType = -1;
            _genesisGrassVisible = false;
            _genesisGrassNeedsClear = false;
            _lastGenesisScanPos = Vector2.Zero;
            _lastGenesisScanTick = uint.MaxValue;

            _getCojDisableWeather = null;
            _getCojWeatherAlpha = null;
            _getCojSunPos = null;
            _getCojColdOpacity = null;
            _getCojKnifeOpacity = null;
            _getCojOxygenOpacity = null;
            _getCojStarTexture = null;
            _cojSkiesBound = false;
            _getCojClearOpacity = null;
            _getCojHotOpacity = null;
            _getCojTyphoonOpacity = null;
            _getCojNuclearOpacity = null;
            _cojGiantLightAsset = null;
            _cojGreatBlastAsset = null;

            _getImproveUiThemeType = null;
            _getImproveItemSlotTheme = null;
            _getImproveItemSlotReady = null;
            _getImproveStackTargets = null;

            _sizeScalingType = null;
            _sizeScalingProjLookup = null;
            _sizeScalingLookupBuilt = false;
            _cachedGelGlovePro = null;
            _gelGloveLookupDone = false;

            WrapProjType = -1;
            DarkSludgeType = -1;
            StellarBlackHoleType = -1;
            CatalystRocksType = -1;
            CatalystNebulaSpearType = -1;
            CatalystNovaBeamType = -1;
            _projSeenThisTickMask = 0;
            _projWasActiveMask = 0;
            ActiveHooksCount = 0;
        }

        public override void PostSetupContent()
        {
            if (Main.dedServ)
                return;

            try
            {
                if (_callGetMiracleParamExcluded != null && _cachedMiracleBlightExcludedNpcs == null)
                    _cachedMiracleBlightExcludedNpcs = _callGetMiracleParamExcluded();

                if (_callGetMiracleShaderExcluded != null && _cachedMiracleBlightShaderExcluded == null)
                    _cachedMiracleBlightShaderExcluded = _callGetMiracleShaderExcluded();
            }
            catch { }
        }

        public override void OnWorldLoad()
        {
            ResetRuntimeCaches();
            if (!Main.dedServ)
            {
                _pixelDictsBound = false;
                _lumTargetsBound = false;
                _sizeScalingLookupBuilt = false;
            }
        }

        public override void ClearWorld()
        {
            ResetRuntimeCaches();
        }

        private static void ResetRuntimeCaches()
        {
            _lavaCacheValid = false;
            _primNonEmptyMask = 0;
            _pixelManagerNonEmptyMask = 0;
            _lumNonEmptyMask = 0;
            _silkyBlurCooldown = 0;
            _improveBlurCooldown = 0;
            _improveCapturedThisFrame = false;
            _miracleBlightRtDrawsThisFrame = 0;
            _lastSilkyBlurTick = uint.MaxValue;
            _lastImproveBlurTick = uint.MaxValue;
            _lastItemPreRenderTick = uint.MaxValue;
            _projSeenThisTickMask = 0;
            _projWasActiveMask = 0;
            _noxusPlayerPostFxTicks = 0;
            _genesisGrassVisible = false;
            _genesisGrassNeedsClear = false;
            _lastGenesisScanTick = uint.MaxValue;
        }

        public override void PreUpdateProjectiles()
        {
            _projWasActiveMask = _projSeenThisTickMask;
            _projSeenThisTickMask = 0;
            if (!Main.dedServ)
            {
                if (_silkyBlurCooldown > 0)
                    _silkyBlurCooldown--;
                if (_improveBlurCooldown > 0)
                    _improveBlurCooldown--;
                if (_noxusPlayerPostFxTicks > 0)
                    _noxusPlayerPostFxTicks--;
            }
        }

        private static bool IsCalamityRenderFixEnabled()
        {
            OptimizerConfig cfg = OptimizerConfig.Instance ?? ModContent.GetInstance<OptimizerConfig>();
            return cfg != null && cfg.EnableCalamityRenderFix;
        }

        private static bool IsModpackMicroFixEnabled()
        {
            OptimizerConfig cfg = OptimizerConfig.Instance ?? ModContent.GetInstance<OptimizerConfig>();
            return cfg != null && cfg.EnableModpackMicroFixes;
        }

        private static void RecordSavedPass()
        {
            _savedModPassesAccum++;
        }

        // -------------------- CalamityMod --------------------
        private static void TryHookCalamityRenderSystems(Mod calamity)
        {
            Assembly calAsm = calamity?.Code;
            if (calAsm == null)
                return;

            _calamityMod = calamity;
            const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            try
            {
                Type primType = calAsm.GetType("CalamityMod.Graphics.Primitives.PrimitivePixelationSystem");
                MethodInfo drawPrims = primType?.GetMethod("DrawPrimsToRenderTarget", AnyStatic);
                MethodInfo drawScaled = primType?.GetMethod("DrawTargetScaled", AnyStatic);
                if (drawPrims != null && drawScaled != null)
                {
                    MonoModHooks.Modify(drawPrims, il =>
                    {
                        var c = new ILCursor(il);
                        var cont = c.DefineLabel();
                        c.Emit(OpCodes.Ldarg_1);
                        c.Emit(OpCodes.Ldarg_2);
                        c.EmitDelegate<Func<int, ICollection, bool>>(ShouldSkipPrimRenderTarget);
                        c.Emit(OpCodes.Brfalse, cont);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(cont);
                    });

                    MonoModHooks.Modify(drawScaled, il =>
                    {
                        var c = new ILCursor(il);
                        var cont = c.DefineLabel();
                        c.Emit(OpCodes.Ldarg_0);
                        c.EmitDelegate<Func<int, bool>>(ShouldSkipPrimScaled);
                        c.Emit(OpCodes.Brfalse, cont);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(cont);
                    });

                    ActiveHooksCount += 2;
                }
            }
            catch { }

            try
            {
                _pixelManagerType = calAsm.GetType("CalamityMod.Systems.Graphic.PixelationSystem.PixelationManager");
                MethodInfo drawCollections = _pixelManagerType?.GetMethod("DrawCollectionsToTarget", AnyStatic);
                MethodInfo drawPixelated = _pixelManagerType?.GetMethod("DrawPixelatedTargets", AnyStatic);
                if (_pixelManagerType != null && drawCollections != null && drawPixelated != null)
                {
                    MonoModHooks.Modify(drawCollections, il =>
                    {
                        var c = new ILCursor(il);
                        var cont = c.DefineLabel();
                        c.Emit(OpCodes.Ldarg_0);
                        c.Emit(OpCodes.Ldarg_2);
                        c.EmitDelegate<Func<object, ICollection, bool>>(ShouldSkipPixelCollections);
                        c.Emit(OpCodes.Brfalse, cont);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(cont);
                    });

                    MonoModHooks.Modify(drawPixelated, il =>
                    {
                        var c = new ILCursor(il);
                        var cont = c.DefineLabel();
                        c.Emit(OpCodes.Ldarg_0);
                        c.EmitDelegate<Func<int, bool>>(ShouldSkipPixelScaled);
                        c.Emit(OpCodes.Brfalse, cont);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(cont);
                    });

                    ActiveHooksCount += 2;
                }
            }
            catch { }

            try
            {
                Type metaballType = calAsm.GetType("CalamityMod.Graphics.Metaballs.MetaballManager");
                MethodInfo anyActive = metaballType?.GetMethod("AnyActiveMetaballsAtLayer", AnyStatic);
                MethodInfo drawMetaballs = metaballType?.GetMethod("DrawMetaballs", AnyStatic);
                if (anyActive != null && drawMetaballs != null)
                {
                    MonoModHooks.Modify(drawMetaballs, il =>
                    {
                        var c = new ILCursor(il);
                        var runOrig = c.DefineLabel();
                        c.EmitDelegate<Func<bool>>(IsCalamityRenderFixEnabled);
                        c.Emit(OpCodes.Brfalse, runOrig);
                        c.Emit(OpCodes.Ldarg_0);
                        c.Emit(OpCodes.Call, anyActive);
                        c.Emit(OpCodes.Brtrue, runOrig);
                        c.EmitDelegate<Action>(RecordSavedPass);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(runOrig);
                    });

                    ActiveHooksCount++;
                }
            }
            catch { }

            try
            {
                Type particleHandlerType = calAsm.GetType("CalamityMod.Particles.GeneralParticleHandler");
                Type particleBaseType = calAsm.GetType("CalamityMod.Particles.Particle");
                FieldInfo activeParticlesField = particleHandlerType?.GetField("activeParticles", AnyStatic);
                MethodInfo drawLayerMethod = particleHandlerType?.GetMethod("DrawParticleCollectionsAtSpecificLayer", AnyStatic);
                if (particleBaseType != null && activeParticlesField != null && drawLayerMethod != null)
                {
                    _getActiveParticles = Expression.Lambda<Func<IList>>(
                        Expression.Convert(Expression.Field(null, activeParticlesField), typeof(IList))
                    ).Compile();

                    ParameterExpression paramObj = Expression.Parameter(typeof(object), "p");
                    MemberExpression drawLayerMember = Expression.PropertyOrField(Expression.Convert(paramObj, particleBaseType), "DrawLayer");
                    _getParticleDrawLayer = Expression.Lambda<Func<object, int>>(
                        Expression.Convert(drawLayerMember, typeof(int)),
                        paramObj
                    ).Compile();

                    MonoModHooks.Modify(drawLayerMethod, il =>
                    {
                        var c = new ILCursor(il);
                        var cont = c.DefineLabel();
                        c.Emit(OpCodes.Ldarg_0);
                        c.EmitDelegate<Func<int, bool>>(ShouldSkipParticleLayer);
                        c.Emit(OpCodes.Brfalse, cont);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(cont);
                    });

                    ActiveHooksCount++;
                }
            }
            catch { }

            try
            {
                Type lavaType = calAsm.GetType("CalamityMod.Systems.Graphic.LiquidSystem.ModLavaStyleSystem");
                MethodInfo updateRt = lavaType?.GetMethod("UpdateRT", AnyStatic);
                if (lavaType != null && updateRt != null)
                {
                    _getLavaInitialized = BuildStaticGetter<bool>(lavaType, "Initialized");
                    _getLavaTexturesReady = BuildStaticGetter<bool>(lavaType, "TextureArrayReady");
                    _getLavaAlpha = BuildStaticGetter<float[]>(lavaType, "LavaAlpha");
                    _getLavaRT = BuildStaticGetter<RenderTarget2D>(lavaType, "LavaRT");
                    _getLavaBlockRT = BuildStaticGetter<RenderTarget2D>(lavaType, "LavaBlockRT");
                    _getLavaSlopeRT = BuildStaticGetter<RenderTarget2D>(lavaType, "LavaSlopeRT");
                    _getLavaWaterfallRT = BuildStaticGetter<RenderTarget2D>(lavaType, "LavaWaterfallRT");

                    if (_getLavaInitialized != null && _getLavaTexturesReady != null && _getLavaAlpha != null &&
                        _getLavaRT != null && _getLavaBlockRT != null && _getLavaSlopeRT != null && _getLavaWaterfallRT != null)
                    {
                        MonoModHooks.Modify(updateRt, il =>
                        {
                            var c = new ILCursor(il);
                            var cont = c.DefineLabel();
                            c.EmitDelegate<Func<bool>>(ShouldSkipLavaRTUpdate);
                            c.Emit(OpCodes.Brfalse, cont);
                            c.Emit(OpCodes.Ret);
                            c.MarkLabel(cont);
                        });

                        ActiveHooksCount++;
                    }
                }

                // 5. MiracleBlight: eliminate per-tick List<int> allocations in ExcludedNPCsForShader & MiracleBlightExcludedNPCs,
                //    and cap/skip full-screen RT capture in DrawForNPC (23.5ms boss-fight NPC draw bottleneck).
                Type drawParamNpcType = calAsm.GetType("CalamityMod.NPCs.CalamityDrawParameterNPC");
                if (drawParamNpcType != null)
                {
                    _getDrawingMiracleBlight = BuildStaticGetter<bool[]>(drawParamNpcType, "DrawingMiracleBlight");
                    MethodInfo getParamExcluded = drawParamNpcType.GetMethod("get_MiracleBlightExcludedNPCs", AnyStatic);
                    if (getParamExcluded != null)
                    {
                        _callGetMiracleParamExcluded = (Func<List<int>>)Delegate.CreateDelegate(typeof(Func<List<int>>), getParamExcluded);
                        MonoModHooks.Modify(getParamExcluded, il =>
                        {
                            var c = new ILCursor(il);
                            var runOrig = c.DefineLabel();
                            c.EmitDelegate<Func<bool>>(CanUseCachedMiracleBlightParamExcluded);
                            c.Emit(OpCodes.Brfalse, runOrig);
                            c.EmitDelegate<Func<List<int>>>(() => _cachedMiracleBlightExcludedNpcs);
                            c.Emit(OpCodes.Ret);
                            c.MarkLabel(runOrig);
                        });

                        ActiveHooksCount++;
                    }
                }

                Type miracleBlightType = calAsm.GetType("CalamityMod.Buffs.DamageOverTime.MiracleBlight");
                if (miracleBlightType != null)
                {
                    MethodInfo getShaderExcluded = miracleBlightType.GetMethod("get_ExcludedNPCsForShader", AnyStatic);
                    if (getShaderExcluded != null)
                    {
                        _callGetMiracleShaderExcluded = (Func<List<int>>)Delegate.CreateDelegate(typeof(Func<List<int>>), getShaderExcluded);
                        MonoModHooks.Modify(getShaderExcluded, il =>
                        {
                            var c = new ILCursor(il);
                            var runOrig = c.DefineLabel();
                            c.EmitDelegate<Func<bool>>(CanUseCachedMiracleBlightShaderExcluded);
                            c.Emit(OpCodes.Brfalse, runOrig);
                            c.EmitDelegate<Func<List<int>>>(() => _cachedMiracleBlightShaderExcluded);
                            c.Emit(OpCodes.Ret);
                            c.MarkLabel(runOrig);
                        });

                        ActiveHooksCount++;
                    }

                    MethodInfo drawForNpc = miracleBlightType.GetMethod("DrawForNPC", AnyStatic);
                    if (drawForNpc != null)
                    {
                        MonoModHooks.Modify(drawForNpc, il =>
                        {
                            var c = new ILCursor(il);
                            var runOrig = c.DefineLabel();
                            c.Emit(OpCodes.Ldarg_2); // int iNPCIndex
                            c.EmitDelegate<Func<int, bool>>(ShouldSkipMiracleBlightShaderDraw);
                            c.Emit(OpCodes.Brfalse, runOrig);
                            c.Emit(OpCodes.Ldarg_0); // On_Main.orig_DrawNPC orig
                            c.Emit(OpCodes.Ldarg_1); // Main self
                            c.Emit(OpCodes.Ldarg_2); // int iNPCIndex
                            c.Emit(OpCodes.Ldarg_3); // bool behindTiles
                            c.EmitDelegate<Action<On_Main.orig_DrawNPC, Main, int, bool>>(InvokeOrigDrawNPC);
                            c.EmitDelegate<Action>(RecordSavedPass);
                            c.Emit(OpCodes.Ret);
                            c.MarkLabel(runOrig);
                        });

                        ActiveHooksCount++;
                    }
                }

                // 6. RendererManager: zero-alloc early exits when no BaseRenderer needs drawing.
                Type rendererMgrType = calAsm.GetType("CalamityMod.Graphics.Renderers.RendererManager");
                Type baseRendererType = calAsm.GetType("CalamityMod.Graphics.Renderers.BaseRenderer");
                if (rendererMgrType != null && baseRendererType != null)
                {
                    _getCalRenderers = BuildStaticGetter<IList>(rendererMgrType, "Renderers");
                    PropertyInfo layerProp = baseRendererType.GetProperty("Layer", AnyInst);
                    PropertyInfo shouldDrawProp = baseRendererType.GetProperty("ShouldDraw", AnyInst);
                    if (layerProp != null)
                        _getCalRendererLayer = BuildInstanceIntGetter(baseRendererType, layerProp);
                    if (shouldDrawProp != null)
                        _getCalRendererShouldDraw = BuildInstanceBoolGetter(baseRendererType, shouldDrawProp);

                    if (_getCalRenderers != null && _getCalRendererShouldDraw != null)
                    {
                        MethodInfo drawAtLayer = rendererMgrType.GetMethod("DrawRendererAtLayer", AnyStatic);
                        if (drawAtLayer != null)
                        {
                            EmitPassThroughSkip1ArgInt(drawAtLayer, ShouldSkipCalRendererAtLayer);
                            ActiveHooksCount++;
                        }

                        MethodInfo drawToTargets = rendererMgrType.GetMethod("DrawToTargets", AnyStatic | AnyInst);
                        if (drawToTargets != null)
                        {
                            EmitPassThroughSkip0Arg(drawToTargets, ShouldSkipCalRendererToTargets);
                            ActiveHooksCount++;
                        }
                    }
                }

                // 7. LoopingTextureForeground (NuclearTorrentForeground): skip 54 EntitySpriteDraw calls when inactive.
                Type loopingType = calAsm.GetType("CalamityMod.ForegroundDrawing.LoopingTextures.LoopingTextureForeground");
                if (loopingType != null)
                {
                    MethodInfo postDrawTiles = loopingType.GetMethod("PostDrawTiles", AnyInst, null, Type.EmptyTypes, null);
                    MethodInfo doesShow = loopingType.GetMethod("DoesThisShow", AnyInst, null, Type.EmptyTypes, null);
                    FieldInfo intensityField = loopingType.GetField("Intensity", AnyInst);
                    if (postDrawTiles != null && doesShow != null && intensityField != null)
                    {
                        ParameterExpression pSelf = Expression.Parameter(typeof(object), "self");
                        UnaryExpression castSelf = Expression.Convert(pSelf, loopingType);
                        _getLoopingDoesThisShow = Expression.Lambda<Func<object, bool>>(
                            Expression.Call(castSelf, doesShow), pSelf).Compile();
                        _getLoopingIntensity = Expression.Lambda<Func<object, float>>(
                            Expression.Field(castSelf, intensityField), pSelf).Compile();
                        ParameterExpression pVal = Expression.Parameter(typeof(float), "v");
                        _setLoopingIntensity = Expression.Lambda<Action<object, float>>(
                            Expression.Assign(Expression.Field(castSelf, intensityField), pVal), pSelf, pVal).Compile();

                        _nuclearTorrentType = calAsm.GetType("CalamityMod.ForegroundDrawing.LoopingTextures.NuclearTorrentForeground");
                        if (_nuclearTorrentType != null)
                            _getNuclearRaindrops = BuildStaticGetter<IList>(_nuclearTorrentType, "Raindrops");

                        MonoModHooks.Modify(postDrawTiles, il =>
                        {
                            var c = new ILCursor(il);
                            var runOrig = c.DefineLabel();
                            c.Emit(OpCodes.Ldarg_0);
                            c.EmitDelegate<Func<object, bool>>(ShouldSkipCalLoopingForeground);
                            c.Emit(OpCodes.Brfalse, runOrig);
                            c.Emit(OpCodes.Ret);
                            c.MarkLabel(runOrig);
                        });
                        ActiveHooksCount++;
                    }
                }

                // 8. TilePingerSystem: skip ConvertAll() allocations when no tile ping is active.
                Type pingerType = calAsm.GetType("CalamityMod.Systems.TilePingerSystem");
                if (pingerType != null)
                {
                    MethodInfo postDrawTiles = pingerType.GetMethod("PostDrawTiles", AnyInst, null, Type.EmptyTypes, null);
                    MethodInfo clearTiles = pingerType.GetMethod("ClearTiles", AnyStatic, null, Type.EmptyTypes, null);
                    Type wulfrumPingType = calAsm.GetType("CalamityMod.Systems.Mechanic.WulfrumPingTileEffect");
                    Type burrowerPingType = calAsm.GetType("CalamityMod.Systems.Mechanic.BurrowerPingTileEffect");

                    if (postDrawTiles != null && clearTiles != null && wulfrumPingType != null)
                    {
                        _getWulfrumPingTimer = BuildStaticGetter<int>(wulfrumPingType, "PingTimer");
                        _getTilePingerSolidDict = BuildStaticGetter<IDictionary>(pingerType, "pingedTiles");
                        _getTilePingerNonSolidDict = BuildStaticGetter<IDictionary>(pingerType, "pingedNonSolidTiles");
                        _callTilePingerClear = (Action)Delegate.CreateDelegate(typeof(Action), clearTiles);

                        if (burrowerPingType != null)
                        {
                            _getBurrowerPingInstance = BuildStaticGetter<object>(burrowerPingType, "Instance");
                            PropertyInfo activeProp = burrowerPingType.GetProperty("Active", AnyInst);
                            if (activeProp != null)
                                _getBurrowerPingActive = BuildInstanceBoolGetter(burrowerPingType, activeProp);
                        }

                        if (_getWulfrumPingTimer != null)
                        {
                            MonoModHooks.Modify(postDrawTiles, il =>
                            {
                                var c = new ILCursor(il);
                                var runOrig = c.DefineLabel();
                                c.EmitDelegate<Func<bool>>(ShouldSkipCalTilePinger);
                                c.Emit(OpCodes.Brfalse, runOrig);
                                c.Emit(OpCodes.Ret);
                                c.MarkLabel(runOrig);
                            });
                            ActiveHooksCount++;
                        }
                    }
                }

                // 9. CalamityPlayer.ModifyDrawInfo: eliminate 2 List<>/34 ModContent allocations per player per draw frame!
                Type calPlayerType = calAsm.GetType("CalamityMod.CalPlayer.CalamityPlayer");
                if (calPlayerType != null)
                {
                    FieldInfo pbField = calPlayerType.GetField("plaguebringerCarapace", AnyInst);
                    MethodInfo modDrawInfo = calPlayerType.GetMethod("ModifyDrawInfo", AnyInst, null, new[] { typeof(PlayerDrawSet).MakeByRefType() }, null);
                    if (pbField != null && modDrawInfo != null)
                    {
                        ParameterExpression pMp = Expression.Parameter(typeof(ModPlayer), "mp");
                        _getCalPlaguebringerCarapace = Expression.Lambda<Func<ModPlayer, bool>>(
                            Expression.Field(Expression.Convert(pMp, calPlayerType), pbField), pMp).Compile();

                        MonoModHooks.Modify(modDrawInfo, il =>
                        {
                            var c = new ILCursor(il);
                            var runOrig = c.DefineLabel();
                            c.Emit(OpCodes.Ldarg_0);
                            c.Emit(OpCodes.Ldarg_1);
                            c.EmitDelegate<CalModifyDrawInfoDelegate>(TryFastCalModifyDrawInfo);
                            c.Emit(OpCodes.Brfalse, runOrig);
                            c.Emit(OpCodes.Ret);
                            c.MarkLabel(runOrig);
                        });
                        ActiveHooksCount++;
                    }
                }

                // 10. MultiVariantWallDrawingSystem: O(1) lookup skipping non-variant wall tiles inside WallDrawing.DrawWalls
                Type multiVarSysType = calAsm.GetType("CalamityMod.Systems.MultiVariantWallDrawingSystem");
                _calMultiVariantWallType = calAsm.GetType("CalamityMod.Walls.MultiVariantModWall");
                Type multiVarNested = multiVarSysType?.GetNestedType("<>c", BindingFlags.NonPublic);
                if (multiVarNested != null && _calMultiVariantWallType != null)
                {
                    MethodInfo wallCb = null;
                    foreach (MethodInfo mi in multiVarNested.GetMethods(AnyInst))
                    {
                        ParameterInfo[] ps = mi.GetParameters();
                        if (ps.Length == 2 && ps[0].ParameterType == typeof(Tile) && ps[1].ParameterType == typeof(Rectangle).MakeByRefType())
                        {
                            wallCb = mi;
                            break;
                        }
                    }

                    if (wallCb != null)
                    {
                        MonoModHooks.Add(wallCb, (OrigCalMultiVariantWall orig, object self, Tile tile, ref Rectangle drawRect) =>
                        {
                            if (IsCalamityRenderFixEnabled())
                            {
                                ushort wall = tile.WallType;
                                bool[] lookup = GetCalMultiVariantWallLookup();
                                if (lookup != null && (wall >= (uint)lookup.Length || !lookup[wall]))
                                    return;
                            }
                            orig(self, tile, ref drawRect);
                        });
                        ActiveHooksCount++;
                    }
                }
            }
            catch { }
        }

        private static void TryHookCalamityCommon(Mod calamity)
        {
            Assembly calAsm = calamity?.Code;
            if (calAsm == null)
                return;

            const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            try
            {
                if (calamity.TryFind<ModProjectile>("ViridVanguardBlade", out ModProjectile viridBlade))
                    ViridVanguardBladeType = viridBlade.Type;

                Type calPlayerType = calAsm.GetType("CalamityMod.CalPlayer.CalamityPlayer");
                if (calPlayerType == null)
                    return;

                FieldInfo dodgeField = calPlayerType.GetField("DodgeEffects", AnyInst);
                if (dodgeField != null)
                {
                    ParameterExpression pMp = Expression.Parameter(typeof(ModPlayer), "mp");
                    _getCalDodgeEffects = Expression.Lambda<Func<ModPlayer, IList>>(
                        Expression.Convert(Expression.Field(Expression.Convert(pMp, calPlayerType), dodgeField), typeof(IList)),
                        pMp).Compile();
                }

                FieldInfo demonAltarField = calPlayerType.GetField("DemonAltarDialogueCooldown", AnyInst);
                if (demonAltarField != null)
                {
                    ParameterExpression pMp = Expression.Parameter(typeof(ModPlayer), "mp");
                    _getCalDemonAltarCooldown = Expression.Lambda<Func<ModPlayer, int>>(
                        Expression.Field(Expression.Convert(pMp, calPlayerType), demonAltarField),
                        pMp).Compile();
                }

                // 1. CalamityPlayer.ResetEffects: skip Main.projectile.Any(...) when 0 ViridVanguardBlade active,
                //    and reuse DodgeEffects List<> via Clear() instead of allocating a new List every tick.
                MethodInfo resetEffects = calPlayerType.GetMethod("ResetEffects", AnyInst, null, Type.EmptyTypes, null);
                if (resetEffects != null)
                {
                    MonoModHooks.Modify(resetEffects, il =>
                    {
                        var c = new ILCursor(il);
                        FieldInfo projField = typeof(Main).GetField("projectile", BindingFlags.Public | BindingFlags.Static);
                        FieldInfo viridField = calPlayerType.GetField("ViridVanguardActiveAttackerThisFrame", AnyInst);
                        if (projField != null && viridField != null && ViridVanguardBladeType > 0)
                        {
                            var scanC = c.Clone();
                            if (scanC.TryGotoNext(MoveType.Before, i => i.MatchLdsfld(projField)))
                            {
                                var stfldC = scanC.Clone();
                                if (stfldC.TryGotoNext(MoveType.Before, i => i.MatchStfld(viridField)) &&
                                    stfldC.Index - scanC.Index <= 10)
                                {
                                    var runScan = scanC.DefineLabel();
                                    var storeRes = stfldC.DefineLabel();
                                    scanC.EmitDelegate<Func<bool>>(ShouldRunViridVanguardScan);
                                    scanC.Emit(OpCodes.Brtrue, runScan);
                                    scanC.Emit(OpCodes.Ldc_I4_0);
                                    scanC.Emit(OpCodes.Br, storeRes);
                                    scanC.MarkLabel(runScan);
                                    stfldC.MarkLabel(storeRes);
                                    ActiveHooksCount++;
                                }
                            }
                        }

                        if (_getCalDodgeEffects != null && dodgeField != null)
                        {
                            var dC = c.Clone();
                            if (dC.TryGotoNext(MoveType.Before,
                                i => i.MatchLdarg(0),
                                i => i.OpCode == OpCodes.Newobj,
                                i => i.MatchStfld(dodgeField)))
                            {
                                var afterStore = dC.Clone();
                                afterStore.Index += 3;
                                var skipAlloc = afterStore.DefineLabel();
                                afterStore.MarkLabel(skipAlloc);

                                dC.Emit(OpCodes.Ldarg_0);
                                dC.EmitDelegate<Func<ModPlayer, bool>>(TryClearCalDodgeEffects);
                                dC.Emit(OpCodes.Brtrue, skipAlloc);
                                ActiveHooksCount++;
                            }
                        }
                    });
                }

                // 2. CalamityPlayer.PostUpdateMiscEffects: check adjTile[26] / miscCounter / cooldown BEFORE Player.inventory.Any closures.
                MethodInfo postUpdMisc = calPlayerType.GetMethod("PostUpdateMiscEffects", AnyInst, null, Type.EmptyTypes, null);
                FieldInfo invField = typeof(Player).GetField("inventory", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo demonTalk = calPlayerType.GetMethod("DemonAltarTalking", AnyInst, null, Type.EmptyTypes, null);
                if (postUpdMisc != null && invField != null && demonTalk != null && _getCalDemonAltarCooldown != null)
                {
                    MonoModHooks.Modify(postUpdMisc, il =>
                    {
                        var c = new ILCursor(il);
                        if (c.TryGotoNext(MoveType.Before,
                            i => i.MatchLdarg(0),
                            i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == "get_Player",
                            i => i.MatchLdfld(invField)))
                        {
                            var talkC = c.Clone();
                            if (talkC.TryGotoNext(MoveType.After, i => i.MatchCall(demonTalk)) &&
                                talkC.Index - c.Index <= 45)
                            {
                                var skipCheck = talkC.DefineLabel();
                                talkC.MarkLabel(skipCheck);
                                c.Emit(OpCodes.Ldarg_0);
                                c.EmitDelegate<Func<ModPlayer, bool>>(ShouldCheckCalDemonAltar);
                                c.Emit(OpCodes.Brfalse, skipCheck);
                                ActiveHooksCount++;
                            }
                        }
                    });
                }
            }
            catch { }
        }

        // -------------------- NoxusBoss (Wrath of the Gods) --------------------
        private static void TryHookNoxusBossRenderSystems(Mod noxus)
        {
            Assembly noxAsm = noxus?.Code;
            if (noxAsm == null)
                return;

            _noxusMod = noxus;
            const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            // 1. PlayerPostProcessingShaderSystem: skip full-screen RT clear + duplicate DrawPlayers() when idle.
            try
            {
                Type playerFxType = noxAsm.GetType("NoxusBoss.Core.Graphics.Players.PlayerPostProcessingShaderSystem");
                if (playerFxType != null)
                {
                    MethodInfo updateTargets = playerFxType.GetMethod("UpdateTargets", AnyStatic, null, Type.EmptyTypes, null);
                    MethodInfo applyFx = playerFxType.GetMethod("ApplyPostProcessingEffect", AnyStatic);
                    _getNoxusFinalPlayerTargets = BuildStaticGetter<IDictionary>(playerFxType, "FinalPlayerTargets");

                    if (applyFx != null)
                    {
                        MonoModHooks.Modify(applyFx, il =>
                        {
                            var c = new ILCursor(il);
                            c.EmitDelegate<Action>(MarkNoxusPlayerPostFxActive);
                        });
                        ActiveHooksCount++;
                    }

                    if (updateTargets != null && applyFx != null)
                    {
                        MonoModHooks.Modify(updateTargets, il =>
                        {
                            var c = new ILCursor(il);
                            var runOrig = c.DefineLabel();
                            c.EmitDelegate<Func<bool>>(ShouldSkipNoxusPlayerPostFx);
                            c.Emit(OpCodes.Brfalse, runOrig);
                            c.Emit(OpCodes.Ret);
                            c.MarkLabel(runOrig);
                        });
                        ActiveHooksCount++;
                    }
                }
            }
            catch { }

            // 2. GenesisGrassTargetManager: skip 8x MSAA RT clear, Dictionary alloc, and 8400-tile scan when 0 GenesisGrass on screen.
            try
            {
                Type grassRtType = noxAsm.GetType("NoxusBoss.Content.Tiles.GenesisComponents.GenesisGrassTargetManager");
                MethodInfo renderWrapper = grassRtType?.GetMethod("RenderToGrassTargetWrapper", AnyStatic, null, Type.EmptyTypes, null);
                if (renderWrapper != null)
                {
                    MonoModHooks.Modify(renderWrapper, il =>
                    {
                        var c = new ILCursor(il);
                        var runOrig = c.DefineLabel();
                        c.EmitDelegate<Func<bool>>(ShouldSkipNoxusGenesisGrassTarget);
                        c.Emit(OpCodes.Brfalse, runOrig);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(runOrig);
                    });
                    ActiveHooksCount++;
                }
            }
            catch { }
        }

        // -------------------- Luminance --------------------
        private static void TryHookLuminanceRenderSystems(Assembly lumAsm)
        {
            if (lumAsm == null)
                return;

            const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            try
            {
                _lumPrimType = lumAsm.GetType("Luminance.Core.Graphics.PrimitivePixelationSystem");
                Type managedRtType = lumAsm.GetType("Luminance.Core.Graphics.ManagedRenderTarget");
                FieldInfo rawTargetField = managedRtType?.GetField("target", BindingFlags.NonPublic | BindingFlags.Instance);
                MethodInfo drawPrims = _lumPrimType?.GetMethod("DrawPrimsToRenderTarget", AnyStatic);
                MethodInfo drawScaled = _lumPrimType?.GetMethod("DrawTargetScaled", AnyStatic);

                if (_lumPrimType != null && rawTargetField != null && drawPrims != null && drawScaled != null)
                {
                    ParameterExpression pObj = Expression.Parameter(typeof(object), "m");
                    _getLumRawTarget = Expression.Lambda<Func<object, RenderTarget2D>>(
                        Expression.Field(Expression.Convert(pObj, managedRtType), rawTargetField),
                        pObj
                    ).Compile();

                    MonoModHooks.Modify(drawPrims, il =>
                    {
                        var c = new ILCursor(il);
                        var cont = c.DefineLabel();
                        c.Emit(OpCodes.Ldarg_0); // RenderTarget2D
                        c.Emit(OpCodes.Ldarg_1); // List<IPixelatedPrimitiveRenderer>
                        c.Emit(OpCodes.Ldarg_2); // Queue<Action>
                        c.EmitDelegate<Func<RenderTarget2D, ICollection, ICollection, bool>>(ShouldSkipLumRenderTarget);
                        c.Emit(OpCodes.Brfalse, cont);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(cont);
                    });

                    MonoModHooks.Modify(drawScaled, il =>
                    {
                        var c = new ILCursor(il);
                        var cont = c.DefineLabel();
                        c.Emit(OpCodes.Ldarg_0); // ManagedRenderTarget
                        c.EmitDelegate<Func<object, bool>>(ShouldSkipLumScaled);
                        c.Emit(OpCodes.Brfalse, cont);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(cont);
                    });

                    ActiveHooksCount += 2;
                }

                // 2. ShaderManager.ApplyScreenFilters: replace .Where().ToList() allocs per EndCapture with 0-alloc fast check.
                const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                Type shaderMgrType = lumAsm.GetType("Luminance.Core.Graphics.ShaderManager");
                Type filterType = lumAsm.GetType("Luminance.Core.Graphics.ManagedScreenFilter");
                FieldInfo filtersField = shaderMgrType?.GetField("filters", AnyStatic);
                MethodInfo applyFilters = shaderMgrType?.GetMethod("ApplyScreenFilters", AnyStatic);
                if (filtersField != null && filterType != null && applyFilters != null)
                {
                    _lumAnyActiveFilter = BuildLuminanceFilterChecker(filtersField, filterType);
                    if (_lumAnyActiveFilter != null)
                    {
                        EmitPassThroughSkip0Arg(applyFilters, ShouldSkipLumScreenFilters);
                        ActiveHooksCount++;
                    }
                }

                // 3. MetaballManager: zero-alloc skip in PrepareMetaballTargets & DrawMetaballTargets when no metaball renders.
                Type metaballMgrType = lumAsm.GetType("Luminance.Core.Graphics.MetaballManager");
                Type metaballType = lumAsm.GetType("Luminance.Core.Graphics.MetaballType");
                if (metaballMgrType != null && metaballType != null)
                {
                    _getLumMetaballTypes = BuildStaticGetter<IList>(metaballMgrType, "MetaballTypes");
                    PropertyInfo shouldRenderProp = metaballType.GetProperty("ShouldRender", AnyInst);
                    if (shouldRenderProp != null)
                        _getLumMetaballShouldRender = BuildInstanceBoolGetter(metaballType, shouldRenderProp);

                    if (_getLumMetaballTypes != null && _getLumMetaballShouldRender != null)
                    {
                        MethodInfo prepMetaballs = metaballMgrType.GetMethod("PrepareMetaballTargets", AnyStatic | AnyInst);
                        if (prepMetaballs != null)
                        {
                            EmitPassThroughSkip0Arg(prepMetaballs, ShouldSkipLumMetaballs);
                            ActiveHooksCount++;
                        }

                        MethodInfo drawMetaballs = metaballMgrType.GetMethod("DrawMetaballTargets", AnyStatic | AnyInst);
                        if (drawMetaballs != null)
                        {
                            EmitPassThroughSkip0Arg(drawMetaballs, ShouldSkipLumMetaballs);
                            ActiveHooksCount++;
                        }
                    }
                }
            }
            catch { }
        }

        // -------------------- CalamityHunt --------------------
        private static void TryHookCalamityHuntRenderSystems(Mod hunt)
        {
            Assembly huntAsm = hunt.Code;
            if (huntAsm == null)
                return;

            const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            // 1. TileEdgeHighlight.CombineTileTargets (huge per-frame idle tile scan + player redraw + RT copy!)
            try
            {
                Type edgeType = huntAsm.GetType("CalamityHunt.Common.Systems.TileEdgeHighlight");
                PropertyInfo activeProp = edgeType?.GetProperty("Active", AnyInstance);
                FieldInfo fadeField = edgeType?.GetField("_fade", AnyInstance);
                MethodInfo combineMethod = edgeType?.GetMethod("CombineTileTargets", AnyInstance);
                if (edgeType != null && activeProp != null && fadeField != null && combineMethod != null)
                {
                    ParameterExpression pObj = Expression.Parameter(typeof(object), "e");
                    UnaryExpression cast = Expression.Convert(pObj, edgeType);
                    _getHuntEdgeActive = Expression.Lambda<Func<object, bool>>(Expression.Property(cast, activeProp), pObj).Compile();
                    _getHuntEdgeFade = Expression.Lambda<Func<object, float>>(Expression.Field(cast, fadeField), pObj).Compile();

                    ParameterInfo[] ps = combineMethod.GetParameters();
                    MethodInfo invokeOrig = ps.Length == 1 ? ps[0].ParameterType.GetMethod("Invoke") : null;
                    if (invokeOrig != null)
                    {
                        MonoModHooks.Modify(combineMethod, il =>
                        {
                            var c = new ILCursor(il);
                            var runFull = c.DefineLabel();
                            c.Emit(OpCodes.Ldarg_0);
                            c.EmitDelegate<Func<object, bool>>(ShouldSkipHuntEdgeHighlight);
                            c.Emit(OpCodes.Brfalse, runFull);
                            c.EmitDelegate<Action>(RecordSavedPass);
                            c.Emit(OpCodes.Ldarg_1);
                            c.Emit(OpCodes.Callvirt, invokeOrig);
                            c.Emit(OpCodes.Ret);
                            c.MarkLabel(runFull);
                        });
                        ActiveHooksCount++;
                    }
                }
            }
            catch { }

            // 2. DarkSludge, ShakerSludgeMetaball, CosmosMetaball
            try
            {
                if (hunt.TryFind<ModProjectile>("DarkSludge", out ModProjectile darkSludgeProj))
                    DarkSludgeType = darkSludgeProj.Type;
                if (hunt.TryFind<ModProjectile>("StellarBlackHole", out ModProjectile blackHoleProj))
                    StellarBlackHoleType = blackHoleProj.Type;

                Type defaultRendererType = huntAsm.GetType("CalamityHunt.Common.Systems.Particles.DefaultParticleRenderer");
                Type huntMainType = huntAsm.GetType("CalamityHunt.CalamityHunt");
                Type cosmosType = huntAsm.GetType("CalamityHunt.Common.Graphics.RenderTargets.CosmosMetaball");
                Type shakerType = huntAsm.GetType("CalamityHunt.Common.Graphics.RenderTargets.ShakerSludgeMetaball");

                if (defaultRendererType != null)
                {
                    _getHuntGlobalParticlesCount = BuildParticleRendererCountGetter(huntMainType, "Particles", defaultRendererType);
                    _getHuntCosmosParticlesCount = BuildParticleRendererCountGetter(cosmosType, "Particles", defaultRendererType);
                    _getHuntSludgeParticlesCount = BuildParticleRendererCountGetter(shakerType, "Particles", defaultRendererType);
                }

                Type sludgeType = huntAsm.GetType("CalamityHunt.Content.Projectiles.Weapons.Ranged.DarkSludge");
                MethodInfo sludgeShapes = sludgeType?.GetMethod("DrawShapes", AnyInstance);
                MethodInfo sludgeDraw = sludgeType?.GetMethod("DrawSludge", AnyInstance);
                if (sludgeShapes != null)
                    EmitPassThroughSkip0Arg(sludgeShapes, ShouldSkipDarkSludge);
                if (sludgeDraw != null)
                    EmitPassThroughSkip1Arg(sludgeDraw, ShouldSkipDarkSludge);

                MethodInfo cosmosDraw = cosmosType?.GetMethod("DrawTarget", AnyInstance);
                if (cosmosDraw != null)
                    EmitPassThroughSkip1Arg(cosmosDraw, ShouldSkipCosmosMetaball);

                MethodInfo shakerDraw = shakerType?.GetMethod("DrawTarget", AnyInstance);
                if (shakerDraw != null)
                    EmitPassThroughSkip1Arg(shakerDraw, ShouldSkipShakerSludgeMetaball);
            }
            catch { }
        }

        private static Func<int> BuildParticleRendererCountGetter(Type ownerType, string propName, Type defaultRendererType)
        {
            if (ownerType == null || defaultRendererType == null)
                return null;

            const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            PropertyInfo ownerProp = ownerType.GetProperty(propName, AnyStatic);
            FieldInfo defField = defaultRendererType.GetField("deferredParticles", AnyInstance);
            FieldInfo immField = defaultRendererType.GetField("immediateParticles", AnyInstance);
            if (ownerProp == null || defField == null || immField == null)
                return null;

            Func<object> getRenderer = Expression.Lambda<Func<object>>(Expression.Property(null, ownerProp)).Compile();
            ParameterExpression pR = Expression.Parameter(typeof(object), "r");
            UnaryExpression cast = Expression.Convert(pR, defaultRendererType);
            Func<object, ICollection> getDef = Expression.Lambda<Func<object, ICollection>>(Expression.Convert(Expression.Field(cast, defField), typeof(ICollection)), pR).Compile();
            Func<object, ICollection> getImm = Expression.Lambda<Func<object, ICollection>>(Expression.Convert(Expression.Field(cast, immField), typeof(ICollection)), pR).Compile();

            return () =>
            {
                object renderer = getRenderer();
                if (renderer == null || !defaultRendererType.IsInstanceOfType(renderer))
                    return 0;
                return (getDef(renderer)?.Count ?? 0) + (getImm(renderer)?.Count ?? 0);
            };
        }

        private static void EmitPassThroughSkip0Arg(MethodInfo method, Func<bool> skipPredicate)
        {
            ParameterInfo[] ps = method.GetParameters();
            MethodInfo invokeOrig = ps.Length == 1 ? ps[0].ParameterType.GetMethod("Invoke") : null;
            if (invokeOrig == null) return;

            MonoModHooks.Modify(method, il =>
            {
                var c = new ILCursor(il);
                var runFull = c.DefineLabel();
                c.EmitDelegate(skipPredicate);
                c.Emit(OpCodes.Brfalse, runFull);
                c.EmitDelegate<Action>(RecordSavedPass);
                c.Emit(method.IsStatic ? OpCodes.Ldarg_0 : OpCodes.Ldarg_1);
                c.Emit(OpCodes.Callvirt, invokeOrig);
                c.Emit(OpCodes.Ret);
                c.MarkLabel(runFull);
            });
            ActiveHooksCount++;
        }

        private static void EmitPassThroughSkip1Arg(MethodInfo method, Func<bool> skipPredicate)
        {
            ParameterInfo[] ps = method.GetParameters();
            MethodInfo invokeOrig = ps.Length == 2 ? ps[0].ParameterType.GetMethod("Invoke") : null;
            if (invokeOrig == null) return;

            MonoModHooks.Modify(method, il =>
            {
                var c = new ILCursor(il);
                var runFull = c.DefineLabel();
                c.EmitDelegate(skipPredicate);
                c.Emit(OpCodes.Brfalse, runFull);
                c.EmitDelegate<Action>(RecordSavedPass);
                if (method.IsStatic)
                {
                    c.Emit(OpCodes.Ldarg_0);
                    c.Emit(OpCodes.Ldarg_1);
                }
                else
                {
                    c.Emit(OpCodes.Ldarg_1);
                    c.Emit(OpCodes.Ldarg_2);
                }
                c.Emit(OpCodes.Callvirt, invokeOrig);
                c.Emit(OpCodes.Ret);
                c.MarkLabel(runFull);
            });
            ActiveHooksCount++;
        }

        // -------------------- CatalystMod --------------------
        private static void TryHookCatalystRenderSystems(Mod catalyst)
        {
            Assembly catAsm = catalyst.Code;
            if (catAsm == null)
                return;

            const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            try
            {
                if (catalyst.TryFind<ModProjectile>("IntergelacticMinionOrbitingRocks", out ModProjectile rock))
                    CatalystRocksType = rock.Type;
                if (catalyst.TryFind<ModProjectile>("NebulaSpear", out ModProjectile spear))
                    CatalystNebulaSpearType = spear.Type;
                if (catalyst.TryFind<ModProjectile>("NovaBeam", out ModProjectile beam))
                    CatalystNovaBeamType = beam.Type;

                if (catalyst.TryFind<ModPlayer>("ParticlePlayer", out ModPlayer partPlayer))
                {
                    _catalystParticlePlayerIdx = partPlayer.Index;
                    FieldInfo foamField = partPlayer.GetType().GetField("foamParticleList1", AnyInstance);
                    if (foamField != null)
                    {
                        ParameterExpression pMp = Expression.Parameter(typeof(ModPlayer), "mp");
                        _getCatalystFoamList = Expression.Lambda<Func<ModPlayer, ICollection>>(
                            Expression.Convert(Expression.Field(Expression.Convert(pMp, partPlayer.GetType()), foamField), typeof(ICollection)),
                            pMp
                        ).Compile();
                    }
                }

                Type nebLayerType = catAsm.GetType("CatalystMod.Graphics.NebulaLayer");
                Type nebMgrType = catAsm.GetType("CatalystMod.Graphics.NebulaManager");
                Type detoursType = catAsm.GetType("CatalystMod.CatalystDetours");

                PropertyInfo nebP = nebLayerType?.GetProperty("NebParticles", AnyInstance);
                PropertyInfo nebS = nebLayerType?.GetProperty("NebMaskedSprites", AnyInstance);
                PropertyInfo mgrLayer = nebMgrType?.GetProperty("NebulaLayer", AnyInstance);

                if (nebLayerType != null && nebP != null && nebS != null && mgrLayer != null)
                {
                    ParameterExpression pLayer = Expression.Parameter(typeof(object), "l");
                    _getCatalystNebParticles = Expression.Lambda<Func<object, ICollection>>(Expression.Convert(Expression.Property(Expression.Convert(pLayer, nebLayerType), nebP), typeof(ICollection)), pLayer).Compile();
                    _getCatalystNebSprites = Expression.Lambda<Func<object, ICollection>>(Expression.Convert(Expression.Property(Expression.Convert(pLayer, nebLayerType), nebS), typeof(ICollection)), pLayer).Compile();

                    ParameterExpression pMgr = Expression.Parameter(typeof(object), "m");
                    _getCatalystManagerLayer = Expression.Lambda<Func<object, object>>(Expression.Convert(Expression.Property(Expression.Convert(pMgr, nebMgrType), mgrLayer), typeof(object)), pMgr).Compile();

                    MethodInfo drawToTarget = nebMgrType.GetMethod("DrawToTarget", AnyInstance);
                    if (drawToTarget != null)
                    {
                        MonoModHooks.Modify(drawToTarget, il =>
                        {
                            var c = new ILCursor(il);
                            var runFull = c.DefineLabel();
                            c.Emit(OpCodes.Ldarg_0); // NebulaManager
                            c.EmitDelegate<Func<object, bool>>(ShouldSkipCatalystNebulaTarget);
                            c.Emit(OpCodes.Brfalse, runFull);
                            c.Emit(OpCodes.Ret);
                            c.MarkLabel(runFull);
                        });
                        ActiveHooksCount++;
                    }

                    MethodInfo drawLayer = nebLayerType.GetMethod("DrawLayer", AnyInstance);
                    if (drawLayer != null)
                    {
                        MonoModHooks.Modify(drawLayer, il =>
                        {
                            var c = new ILCursor(il);
                            var runFull = c.DefineLabel();
                            c.Emit(OpCodes.Ldarg_0); // NebulaLayer
                            c.EmitDelegate<Func<object, bool>>(ShouldSkipCatalystNebulaLayer);
                            c.Emit(OpCodes.Brfalse, runFull);
                            c.Emit(OpCodes.Ret);
                            c.MarkLabel(runFull);
                        });
                        ActiveHooksCount++;
                    }
                }

                MethodInfo drawProjHook = detoursType?.GetMethod("Main_DrawProjectiles", AnyStatic);
                if (drawProjHook != null)
                {
                    EmitPassThroughSkip1Arg(drawProjHook, ShouldSkipCatalystDrawProjectiles);
                }

                // Skip CatalystDetours.Main_DrawPlayers_AfterProjectiles (SpriteBatch.Begin/End + 1001-proj scan) when idle
                string[] catFlameNames =
                {
                    "AstragelgunFlamethrower",
                    "BreathofGlaciesFlamethrower",
                    "RepentanceFlamethrower",
                    "StaticInfernoFlamethrower",
                    "StaticInfernoFlamethrowerOrb",
                    "DesertScorcherSpray",
                    "PlasmilegionFlamethrower"
                };
                var flameTypes = new int[catFlameNames.Length];
                for (int i = 0; i < catFlameNames.Length; i++)
                    flameTypes[i] = catalyst.TryFind<ModProjectile>(catFlameNames[i], out ModProjectile fp) ? fp.Type : -1;
                CatalystPostDrawFlamethrowerTypes = flameTypes;

                Type legacyPartSys = catAsm.GetType("CatalystMod.LegacyParticleSystem");
                FieldInfo postDrawField = legacyPartSys?.GetField("PostDrawPlayers", AnyStatic);
                Type partLayerType = catAsm.GetType("CatalystMod.Effects.Particles.ParticleLayer`1");
                if (postDrawField != null)
                {
                    object layerObj = postDrawField.GetValue(null);
                    FieldInfo listField = layerObj?.GetType().GetField("_particles", AnyInstance);
                    if (layerObj != null && listField != null)
                    {
                        _getCatalystPostDrawParticles = Expression.Lambda<Func<ICollection>>(
                            Expression.Convert(Expression.Field(Expression.Constant(layerObj), listField), typeof(ICollection))
                        ).Compile();
                    }
                }

                MethodInfo drawPlayersHook = detoursType?.GetMethod("Main_DrawPlayers_AfterProjectiles", AnyStatic);
                if (drawPlayersHook != null)
                {
                    EmitPassThroughSkip0Arg(drawPlayersHook, ShouldSkipCatalystDrawPlayersAfter);
                }

                // Skip CatalystParticleHelper.DrawPlayerFoam (new List<int> + 1001-proj scan) when no foam/beam active
                Type partHelperType = catAsm.GetType("CatalystMod.CatalystParticleHelper");
                MethodInfo drawPlayerFoam = partHelperType?.GetMethod("DrawPlayerFoam", AnyStatic);
                if (drawPlayerFoam != null)
                {
                    MonoModHooks.Modify(drawPlayerFoam, il =>
                    {
                        var c = new ILCursor(il);
                        var runOrig = c.DefineLabel();
                        c.Emit(OpCodes.Ldarg_1); // Player
                        c.EmitDelegate<Func<Player, bool>>(ShouldSkipCatalystSinglePlayerFoam);
                        c.Emit(OpCodes.Brfalse, runOrig);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(runOrig);
                    });
                    ActiveHooksCount++;
                }
            }
            catch { }
        }

        // -------------------- SilkyUIFramework --------------------
        private static void TryHookSilkyUIRenderSystems(Assembly silkyAsm)
        {
            if (silkyAsm == null)
                return;

            const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags AnyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            try
            {
                Type blurSysType = silkyAsm.GetType("SilkyUIFramework.BlurMakeSystem");
                Type baseBodyType = silkyAsm.GetType("SilkyUIFramework.Elements.BaseBody");

                if (blurSysType != null)
                    _getSilkyBlurRT = BuildStaticGetter<RenderTarget2D>(blurSysType, "BlurRenderTarget");

                MethodInfo kawaseSingle = blurSysType?.GetMethod("KawaseBlur", AnyStatic, null, new[] { typeof(RenderTarget2D) }, null);
                MethodInfo drawBlurRegions = baseBodyType?.GetMethod("DrawBlurRegions", AnyInstance);

                if (drawBlurRegions != null)
                {
                    MonoModHooks.Modify(drawBlurRegions, il =>
                    {
                        var c = new ILCursor(il);
                        while (c.TryGotoNext(MoveType.Before, i =>
                            (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                            i.Operand is MethodReference mr &&
                            mr.Name == "SampleVersion"))
                        {
                            c.EmitDelegate<Action>(MarkSilkyBlurUsed);
                            c.Index++;
                        }
                    });
                    ActiveHooksCount++;
                }

                if (kawaseSingle != null)
                {
                    MonoModHooks.Modify(kawaseSingle, il =>
                    {
                        var c = new ILCursor(il);
                        var runFull = c.DefineLabel();
                        c.EmitDelegate<Func<bool>>(ShouldSkipSilkyFullScreenBlur);
                        c.Emit(OpCodes.Brfalse, runFull);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(runFull);
                    });
                    ActiveHooksCount++;
                }
            }
            catch { }
        }

        // -------------------- WHummusMultiModBalancing --------------------
        private static void TryHookWHummusClient(Assembly whAsm)
        {
            if (whAsm == null)
                return;

            try
            {
                _sizeScalingType = whAsm.GetType("WHummusMultiModBalancing.Content.ItemChanges.WeaponChanges.General.ProjectileSizeScaling");
                MethodInfo preDraw = _sizeScalingType?.GetMethod("PreDraw", BindingFlags.Public | BindingFlags.Instance);
                if (_sizeScalingType != null && preDraw != null)
                {
                    MonoModHooks.Modify(preDraw, il =>
                    {
                        var c = new ILCursor(il);
                        var runOrig = c.DefineLabel();
                        c.EmitDelegate<Func<bool>>(IsModpackMicroFixEnabled);
                        c.Emit(OpCodes.Brfalse, runOrig);
                        c.Emit(OpCodes.Ldarg_1);
                        c.EmitDelegate<Func<Projectile, bool>>(IsTrackedSizeScalingProjectile);
                        c.Emit(OpCodes.Brtrue, runOrig);
                        c.EmitDelegate<Action>(RecordSavedPass);
                        c.Emit(OpCodes.Ldc_I4_1);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(runOrig);
                    });

                    ActiveHooksCount++;
                }
            }
            catch { }
        }

        private static void TryHookWHummusCommon(Assembly whAsm)
        {
            if (whAsm == null)
                return;

            try
            {
                Type stealthType = whAsm.GetType("WHummusMultiModBalancing.Content.ItemChanges.WeaponChanges.General.StealthConsumption");
                MethodInfo aiMethod = stealthType?.GetMethod("AI", BindingFlags.Public | BindingFlags.Instance);
                MethodInfo getModMethod = typeof(ModLoader).GetMethod("GetMod", BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(string) }, null);
                if (aiMethod == null || getModMethod == null)
                    return;

                MonoModHooks.Modify(aiMethod, il =>
                {
                    var c = new ILCursor(il);
                    if (c.TryGotoNext(MoveType.Before,
                        i => i.MatchLdstr("ThoriumMod"),
                        i => i.MatchCall(getModMethod),
                        i => i.MatchLdstr("GelGlovePro"),
                        i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                             i.Operand is MethodReference mr &&
                             mr.Name == "Find"))
                    {
                        c.RemoveRange(4);
                        c.EmitDelegate<Func<ModProjectile>>(GetCachedGelGlovePro);
                        ActiveHooksCount++;
                    }
                });
            }
            catch { }
        }

        // -------------------- HomewardRagnarok --------------------
        private static void TryHookHomewardWrapDetection(Assembly hrAsm, Mod cojMod)
        {
            if (hrAsm == null || cojMod == null)
                return;

            try
            {
                if (!cojMod.TryFind<ModProjectile>("Wrap_proj", out ModProjectile wrapProj))
                    return;

                WrapProjType = wrapProj.Type;
                Type wrapDetectType = hrAsm.GetType("HomewardRagnarok.Mods.ContinentOfJourneyRebalance.WrapDetection");
                MethodInfo aiMethod = wrapDetectType?.GetMethod("AI", BindingFlags.Public | BindingFlags.Instance);
                if (aiMethod != null)
                {
                    MonoModHooks.Modify(aiMethod, il =>
                    {
                        var c = new ILCursor(il);
                        var runOrig = c.DefineLabel();
                        c.EmitDelegate<Func<bool>>(ShouldRunWrapDetection);
                        c.Emit(OpCodes.Brtrue, runOrig);
                        c.EmitDelegate<Action>(RecordSavedPass);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(runOrig);
                    });

                    ActiveHooksCount++;
                }
            }
            catch { }
        }

        // -------------------- InfernumMode --------------------
        private delegate void ActLikeNoMoonFastDelegate(On_TileLightScanner.orig_GetTileLight orig, TileLightScanner self, int x, int y, out Vector3 outputColor);

        private static void TryHookInfernumRenderSystems(Mod infernum)
        {
            Assembly infernumAsm = infernum?.Code;
            if (infernumAsm == null)
                return;

            const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            try
            {
                InfernumPulseRingType = infernumAsm.GetType("InfernumMode.Common.BaseEntities.BasePulseRingProjectile");
                InfernumCullDrawerType = infernumAsm.GetType("InfernumMode.Common.Graphics.Interfaces.IScreenCullDrawer");
                InfernumSpecializedType = infernumAsm.GetType("InfernumMode.Common.Graphics.Interfaces.ISpecializedDrawRegion");
                InfernumAboveWaterType = infernumAsm.GetType("InfernumMode.Common.Graphics.Interfaces.IAboveWaterProjectileDrawer");

                Type screenEffectType = infernumAsm.GetType("InfernumMode.Common.Graphics.ScreenEffects.ScreenEffectSystem");
                if (screenEffectType != null)
                {
                    _getInfernumBlurActive = BuildStaticGetter<bool>(screenEffectType, "BlurActive");
                    _getInfernumFlashActive = BuildStaticGetter<bool>(screenEffectType, "FlashActive");
                    _getInfernumBarActive = BuildStaticGetter<bool>(screenEffectType, "ScreenBarActive");
                }

                // 1. FilterCaptureDetourManager.EndCaptureManager: skip redundant 2x full-screen RT swaps & list alloc when idle.
                Type filterCaptureType = infernumAsm.GetType("InfernumMode.Common.Graphics.ScreenEffects.FilterCaptureDetourManager");
                MethodInfo endCapture = filterCaptureType?.GetMethod("EndCaptureManager", AnyInst | AnyStatic);
                if (endCapture != null && _getInfernumBlurActive != null && _getInfernumFlashActive != null && _getInfernumBarActive != null)
                {
                    int argOffset = endCapture.IsStatic ? 0 : 1;
                    MonoModHooks.Modify(endCapture, il =>
                    {
                        var c = new ILCursor(il);
                        var runOrig = c.DefineLabel();
                        c.EmitDelegate<Func<bool>>(ShouldSkipInfernumEndCapture);
                        c.Emit(OpCodes.Brfalse, runOrig);
                        c.Emit(OpCodes.Ldarg, argOffset + 0); // orig
                        c.Emit(OpCodes.Ldarg, argOffset + 1); // self
                        c.Emit(OpCodes.Ldarg, argOffset + 2); // finalTexture
                        c.Emit(OpCodes.Ldarg, argOffset + 3); // screenTarget1
                        c.Emit(OpCodes.Ldarg, argOffset + 4); // screenTarget2
                        c.Emit(OpCodes.Ldarg, argOffset + 5); // clearColor
                        c.EmitDelegate<Action<
                            Terraria.Graphics.Effects.On_FilterManager.orig_EndCapture,
                            Terraria.Graphics.Effects.FilterManager,
                            RenderTarget2D,
                            RenderTarget2D,
                            RenderTarget2D,
                            Color>>(InvokeOrigEndCapture);
                        c.EmitDelegate<Action>(RecordSavedPass);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(runOrig);
                    });

                    ActiveHooksCount++;
                }

                // 2. ScreenOverlaysSystem.DrawCulledProjectiles / DrawSpecializedProjectileGroups / DrawAboveWaterProjectiles: O(1) skip.
                Type overlaysType = infernumAsm.GetType("InfernumMode.Core.GlobalInstances.Systems.ScreenOverlaysSystem");
                if (overlaysType != null)
                {
                    MethodInfo drawCulled = overlaysType.GetMethod("DrawCulledProjectiles", AnyStatic);
                    if (drawCulled != null)
                    {
                        MonoModHooks.Modify(drawCulled, il =>
                        {
                            var c = new ILCursor(il);
                            var runOrig = c.DefineLabel();
                            c.EmitDelegate<Func<bool>>(ShouldSkipInfernumCulledProjectiles);
                            c.Emit(OpCodes.Brfalse, runOrig);
                            c.EmitDelegate<Action>(RestoreAlphaBlendAfterCullSkip);
                            c.EmitDelegate<Action>(RecordSavedPass);
                            c.Emit(OpCodes.Ret);
                            c.MarkLabel(runOrig);
                        });

                        ActiveHooksCount++;
                    }

                    MethodInfo drawSpec = overlaysType.GetMethod("DrawSpecializedProjectileGroups", AnyStatic);
                    if (drawSpec != null)
                    {
                        EmitPassThroughSkip0Arg(drawSpec, ShouldSkipInfernumSpecializedProjectiles);
                        ActiveHooksCount++;
                    }

                    MethodInfo drawAboveWater = overlaysType.GetMethod("DrawAboveWaterProjectiles", AnyStatic, null, Type.EmptyTypes, null);
                    if (drawAboveWater != null)
                    {
                        MonoModHooks.Modify(drawAboveWater, il =>
                        {
                            var c = new ILCursor(il);
                            var runOrig = c.DefineLabel();
                            c.EmitDelegate<Func<bool>>(ShouldSkipInfernumAboveWater);
                            c.Emit(OpCodes.Brfalse, runOrig);
                            c.EmitDelegate<Action>(RecordSavedPass);
                            c.Emit(OpCodes.Ret);
                            c.MarkLabel(runOrig);
                        });
                        ActiveHooksCount++;
                    }
                }

                // 3. AEWShadowFormDrawSystem.WhatTheFuck: skip 4x SpriteBatch Begin/End flushes + shader apply when idle.
                Type aewDrawType = infernumAsm.GetType("InfernumMode.Common.Graphics.ScreenEffects.AEWShadowFormDrawSystem");
                Type shadowSysType = infernumAsm.GetType("InfernumMode.Common.Graphics.ScreenEffects.ShadowIllusionDrawSystem");
                Type crystalType = infernumAsm.GetType("InfernumMode.Content.Tiles.Abyss.LargeLumenylCrystal");
                Type portalType = infernumAsm.GetType("InfernumMode.Content.Tiles.Colosseum.ColosseumPortal");
                if (aewDrawType != null && overlaysType != null && shadowSysType != null && crystalType != null && portalType != null)
                {
                    _getInfernumShadowProjsExist = BuildStaticGetter<bool>(shadowSysType, "ShadowProjectilesExist");
                    _getInfernumTopOfBlur = BuildStaticGetter<ICollection>(overlaysType, "ThingsToDrawOnTopOfBlur");
                    _getInfernumTopOfBlurAdd = BuildStaticGetter<ICollection>(overlaysType, "ThingsToDrawOnTopOfBlurAdditive");
                    _getInfernumAewEyesCache = BuildStaticGetter<ICollection>(aewDrawType, "AEWEyesDrawCache");
                    _getInfernumCrystalCache = BuildStaticGetter<ICollection>(crystalType, "CrystalCache");
                    _getInfernumPortalCache = BuildStaticGetter<ICollection>(portalType, "PortalCache");
                    MethodInfo defineCrystals = crystalType.GetMethod("DefineCrystalDrawers", AnyStatic, null, Type.EmptyTypes, null);
                    if (defineCrystals != null)
                        _callInfernumDefineCrystals = (Action)Delegate.CreateDelegate(typeof(Action), defineCrystals);

                    if (ModLoader.TryGetMod("CalamityMod", out Mod calMod) &&
                        calMod.TryFind<ModNPC>("PrimordialWyrmHead", out ModNPC wyrmNpc))
                    {
                        _infernumWyrmNpcType = wyrmNpc.Type;
                    }

                    MethodInfo whatTheFuck = aewDrawType.GetMethod("WhatTheFuck", AnyInst, null, Type.EmptyTypes, null);
                    if (whatTheFuck != null && _getInfernumShadowProjsExist != null && _getInfernumTopOfBlur != null &&
                        _getInfernumTopOfBlurAdd != null && _getInfernumAewEyesCache != null &&
                        _getInfernumCrystalCache != null && _getInfernumPortalCache != null)
                    {
                        MonoModHooks.Modify(whatTheFuck, il =>
                        {
                            var c = new ILCursor(il);
                            var runOrig = c.DefineLabel();
                            c.EmitDelegate<Func<bool>>(ShouldSkipInfernumAewPostDraw);
                            c.Emit(OpCodes.Brfalse, runOrig);
                            c.EmitDelegate<Action>(RecordSavedPass);
                            c.Emit(OpCodes.Ret);
                            c.MarkLabel(runOrig);
                        });
                        ActiveHooksCount++;
                    }
                }

                // 4. EmpressUltimateAttackLightSystem: cache StolenCelestialObject position/timeLeft once per frame
                //    so ActLikeTheresNoMoon never scans Main.projectile 8,000x/frame on worker threads!
                Type empressLightType = infernumAsm.GetType("InfernumMode.Core.GlobalInstances.Systems.EmpressUltimateAttackLightSystem");
                if (empressLightType != null)
                {
                    if (infernum.TryFind<ModProjectile>("StolenCelestialObject", out ModProjectile stolenProj))
                        _stolenCelestialProjType = stolenProj.Type;
                    _getInfernumCelestialNotInSky = BuildStaticGetter<bool>(empressLightType, "CelestialObjectNotInSkyForNextFrame");

                    MethodInfo modSun = empressLightType.GetMethod("ModifySunLightColor", AnyInst);
                    MethodInfo actNoMoon = empressLightType.GetMethod("ActLikeTheresNoMoon", AnyInst);
                    if (modSun != null && actNoMoon != null && _getInfernumCelestialNotInSky != null && _stolenCelestialProjType > 0)
                    {
                        MonoModHooks.Modify(modSun, il =>
                        {
                            var c = new ILCursor(il);
                            while (c.TryGotoNext(MoveType.Before, i => i.OpCode == OpCodes.Ret))
                            {
                                c.EmitDelegate<Action>(UpdateInfernumCelestialCache);
                                c.Index++;
                            }
                        });

                        MonoModHooks.Modify(actNoMoon, il =>
                        {
                            var c = new ILCursor(il);
                            var runOrig = c.DefineLabel();
                            c.EmitDelegate<Func<bool>>(IsModpackMicroFixEnabled);
                            c.Emit(OpCodes.Brfalse, runOrig);
                            c.Emit(OpCodes.Ldarg_1); // orig
                            c.Emit(OpCodes.Ldarg_2); // TileLightScanner self
                            c.Emit(OpCodes.Ldarg_3); // int x
                            c.Emit(OpCodes.Ldarg_S, (byte)4); // int y
                            c.Emit(OpCodes.Ldarg_S, (byte)5); // out Vector3 outputColor
                            c.EmitDelegate<ActLikeNoMoonFastDelegate>(FastInfernumActLikeNoMoon);
                            c.Emit(OpCodes.Ret);
                            c.MarkLabel(runOrig);
                        });
                        ActiveHooksCount += 2;
                    }
                }
            }
            catch { }
        }

        // -------------------- ImproveGame --------------------
        private static void TryHookImproveGameRenderSystems(Mod improveGame)
        {
            Assembly improveAsm = improveGame?.Code;
            if (improveAsm == null)
                return;

            const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            try
            {
                Type blurSysType = improveAsm.GetType("ImproveGame.UIFramework.BlurMakeSystem");
                if (blurSysType == null)
                    return;

                _getImproveBlurAvailable = BuildStaticGetter<bool>(blurSysType, "BlurAvailable");
                _getImproveSingleBlur = BuildStaticGetter<bool>(blurSysType, "SingleBlur");
                _getImproveBlurRT = BuildStaticGetter<RenderTarget2D>(blurSysType, "BlurRenderTarget");

                MethodInfo watchMethod = blurSysType.GetMethod("WatchRenderTarget", AnyStatic);
                if (watchMethod != null)
                    _callImproveWatchRT = (Action)Delegate.CreateDelegate(typeof(Action), watchMethod);

                MethodInfo makeKawase0 = blurSysType.GetMethod("MakeKawaseBlur", AnyStatic, null, Type.EmptyTypes, null);
                MethodInfo makeKawase1 = blurSysType.GetMethod("MakeKawaseBlur", AnyStatic, null, new[] { typeof(RenderTarget2D) }, null);
                if (makeKawase1 != null)
                    _callImproveMakeKawaseWithRT = (Action<RenderTarget2D>)Delegate.CreateDelegate(typeof(Action<RenderTarget2D>), makeKawase1);

                MethodInfo onChatBubbles = blurSysType.GetMethod("On_Main_DrawPlayerChatBubbles", AnyInst | AnyStatic);
                MethodInfo onDrawInterface = blurSysType.GetMethod("On_Main_DrawInterface", AnyInst | AnyStatic);

                if (makeKawase0 != null && _callImproveMakeKawaseWithRT != null && onChatBubbles != null && onDrawInterface != null)
                {
                    MonoModHooks.Modify(makeKawase0, il =>
                    {
                        var c = new ILCursor(il);
                        var runOrig = c.DefineLabel();
                        c.EmitDelegate<Func<bool>>(OnImproveBlurRequested);
                        c.Emit(OpCodes.Brfalse, runOrig);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(runOrig);
                    });

                    int chatOffset = onChatBubbles.IsStatic ? 0 : 1;
                    MonoModHooks.Modify(onChatBubbles, il =>
                    {
                        var c = new ILCursor(il);
                        var runOrig = c.DefineLabel();
                        c.EmitDelegate<Func<bool>>(ShouldSkipImproveCapture);
                        c.Emit(OpCodes.Brfalse, runOrig);
                        c.Emit(OpCodes.Ldarg, chatOffset + 0); // orig
                        c.Emit(OpCodes.Ldarg, chatOffset + 1); // self
                        c.EmitDelegate<Action<On_Main.orig_DrawPlayerChatBubbles, Main>>(InvokeOrigDrawChatBubbles);
                        c.EmitDelegate<Action>(RecordSavedPass);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(runOrig);
                    });

                    int uiOffset = onDrawInterface.IsStatic ? 0 : 1;
                    MonoModHooks.Modify(onDrawInterface, il =>
                    {
                        var c = new ILCursor(il);
                        var runOrig = c.DefineLabel();
                        c.EmitDelegate<Func<bool>>(ShouldSkipImproveDrawInterface);
                        c.Emit(OpCodes.Brfalse, runOrig);
                        c.Emit(OpCodes.Ldarg, uiOffset + 0); // orig
                        c.Emit(OpCodes.Ldarg, uiOffset + 1); // self
                        c.Emit(OpCodes.Ldarg, uiOffset + 2); // gameTime
                        c.EmitDelegate<Action<On_Main.orig_DrawInterface, Main, GameTime>>(InvokeOrigDrawInterface);
                        c.EmitDelegate<Action>(RecordSavedPass);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(runOrig);
                    });

                    ActiveHooksCount += 3;
                }
            }
            catch { }

            TryHookImproveGameRenderTargetContentSystem(improveAsm);
        }

        // -------------------- Daybreak --------------------
        private static void TryHookDaybreakRenderSystems(Assembly daybreakAsm)
        {
            if (daybreakAsm == null)
                return;

            const BindingFlags AnyAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

            try
            {
                Type itemPreType = daybreakAsm.GetType("Daybreak.Common.Features.Rendering.ItemPreRenderer");
                MethodInfo updateRenders = itemPreType?.GetMethod("UpdateItemRenders", AnyAll);
                if (updateRenders != null)
                {
                    int argOffset = updateRenders.IsStatic ? 0 : 1;
                    MonoModHooks.Modify(updateRenders, il =>
                    {
                        var c = new ILCursor(il);
                        var runOrig = c.DefineLabel();
                        c.EmitDelegate<Func<bool>>(ShouldSkipDaybreakItemPreRender);
                        c.Emit(OpCodes.Brfalse, runOrig);
                        c.Emit(OpCodes.Ldarg, argOffset + 0); // orig
                        c.Emit(OpCodes.Ldarg, argOffset + 1); // self
                        c.Emit(OpCodes.Ldarg, argOffset + 2); // gameTime
                        c.EmitDelegate<Action<On_Main.orig_DoDraw, Main, GameTime>>(InvokeOrigDoDraw);
                        c.EmitDelegate<Action>(RecordSavedPass);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(runOrig);
                    });

                    ActiveHooksCount++;
                }
            }
            catch { }
        }

        // -------------------- Nitrate --------------------
        private static void TryHookNitrateFixes(Assembly nitrateAsm)
        {
            if (nitrateAsm == null)
                return;

            const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            try
            {
                Type chunkCollType = nitrateAsm.GetType("Nitrate.Optimizations.ChunkCollection");
                Type chunkType = nitrateAsm.GetType("Nitrate.Optimizations.Chunk");
                if (chunkCollType == null || chunkType == null)
                    return;

                MethodInfo removeAndPop = chunkCollType.GetMethod(
                    "RemoveOutOfBoundsAndPopulate",
                    AnyInst,
                    null,
                    new[] { typeof(int), typeof(int), typeof(int), typeof(int) },
                    null);

                if (removeAndPop == null)
                    return;

                MethodInfo genericBuilder = typeof(ModpackCompatHooksSystem).GetMethod(
                    nameof(BuildNitrateChunkHandler),
                    BindingFlags.NonPublic | BindingFlags.Static);

                if (genericBuilder == null)
                    return;

                _nitrateSafeRemoveChunks = genericBuilder
                    .MakeGenericMethod(chunkType)
                    .Invoke(null, new object[] { chunkCollType }) as Action<object, int, int, int, int>;

                if (_nitrateSafeRemoveChunks != null)
                {
                    MonoModHooks.Modify(removeAndPop, il =>
                    {
                        var c = new ILCursor(il);
                        c.Emit(OpCodes.Ldarg_0); // this (ChunkCollection)
                        c.Emit(OpCodes.Ldarg_1); // int topX
                        c.Emit(OpCodes.Ldarg_2); // int bottomX
                        c.Emit(OpCodes.Ldarg_3); // int topY
                        c.Emit(OpCodes.Ldarg_S, (byte)4); // int bottomY
                        c.EmitDelegate<Action<object, int, int, int, int>>(InvokeNitrateSafeRemoveChunks);
                        c.Emit(OpCodes.Ret);
                    });

                    ActiveHooksCount++;
                }
            }
            catch { }
        }

        private static Func<T> BuildStaticGetter<T>(Type type, string memberName)
        {
            const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            PropertyInfo prop = type.GetProperty(memberName, Flags);
            if (prop != null)
                return Expression.Lambda<Func<T>>(Expression.Convert(Expression.Property(null, prop), typeof(T))).Compile();

            FieldInfo field = type.GetField(memberName, Flags);
            if (field != null)
                return Expression.Lambda<Func<T>>(Expression.Convert(Expression.Field(null, field), typeof(T))).Compile();

            return null;
        }

        // -------------------- Runtime Predicate Helpers --------------------
        private static bool ShouldSkipPrimRenderTarget(int layerMask, ICollection pixelPrimitives)
        {
            bool hasItems = pixelPrimitives != null && pixelPrimitives.Count > 0;
            if (hasItems)
                _primNonEmptyMask |= layerMask;
            else
                _primNonEmptyMask &= ~layerMask;

            if (!IsCalamityRenderFixEnabled())
                return false;

            if (!hasItems)
            {
                _savedModPassesAccum++;
                return true;
            }
            return false;
        }

        private static bool ShouldSkipPrimScaled(int layerMask)
        {
            if (!IsCalamityRenderFixEnabled())
                return false;

            if ((_primNonEmptyMask & layerMask) == 0)
            {
                _savedModPassesAccum++;
                return true;
            }
            return false;
        }

        private static void EnsurePixelDictsBound()
        {
            if (_pixelDictsBound || _pixelManagerType == null)
                return;

            var dicts = new object[PixelTargetFieldNames.Length];
            const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            for (int i = 0; i < PixelTargetFieldNames.Length; i++)
            {
                object val = _pixelManagerType.GetField(PixelTargetFieldNames[i], Flags)?.GetValue(null);
                if (val == null)
                    return;
                dicts[i] = val;
            }

            _pixelTargetDicts = dicts;
            _pixelDictsBound = true;
        }

        private static bool ShouldSkipPixelCollections(object targetDict, ICollection drawers)
        {
            EnsurePixelDictsBound();
            bool hasDrawers = drawers != null && drawers.Count > 0;

            if (_pixelDictsBound && targetDict != null)
            {
                for (int i = 0; i < _pixelTargetDicts.Length; i++)
                {
                    if (ReferenceEquals(targetDict, _pixelTargetDicts[i]))
                    {
                        int bit = 1 << i;
                        if (hasDrawers)
                            _pixelManagerNonEmptyMask |= bit;
                        else
                            _pixelManagerNonEmptyMask &= ~bit;
                        break;
                    }
                }
            }

            if (!IsCalamityRenderFixEnabled())
                return false;

            if (!hasDrawers)
            {
                _savedModPassesAccum++;
                return true;
            }
            return false;
        }

        private static bool ShouldSkipPixelScaled(int layerMask)
        {
            if (!IsCalamityRenderFixEnabled() || !_pixelDictsBound)
                return false;

            if ((_pixelManagerNonEmptyMask & layerMask) == 0)
            {
                _savedModPassesAccum++;
                return true;
            }
            return false;
        }

        private static bool ShouldSkipParticleLayer(int layerMask)
        {
            if (!IsCalamityRenderFixEnabled() || _getActiveParticles == null || _getParticleDrawLayer == null)
                return false;

            IList list = _getActiveParticles();
            if (list == null || list.Count == 0)
            {
                _savedModPassesAccum++;
                return true;
            }

            int count = list.Count;
            for (int i = 0; i < count; i++)
            {
                object p = list[i];
                if (p != null && _getParticleDrawLayer(p) == layerMask)
                    return false;
            }

            _savedModPassesAccum++;
            return true;
        }

        private static bool IsValidRT(RenderTarget2D rt)
        {
            return rt != null && !rt.IsDisposed && !rt.IsContentLost;
        }

        private static bool ShouldSkipLavaRTUpdate()
        {
            if (!IsCalamityRenderFixEnabled() || Main.gameMenu)
                return false;

            if (!_getLavaInitialized() || !_getLavaTexturesReady())
                return false;

            RenderTarget2D rt0 = _getLavaRT();
            RenderTarget2D rt1 = _getLavaBlockRT();
            RenderTarget2D rt2 = _getLavaSlopeRT();
            RenderTarget2D rt3 = _getLavaWaterfallRT();

            if (!IsValidRT(rt0) || !IsValidRT(rt1) || !IsValidRT(rt2) || !IsValidRT(rt3))
            {
                _lavaCacheValid = false;
                return false;
            }

            bool sameTargets = ReferenceEquals(rt0, _lastLavaRtRef) &&
                               ReferenceEquals(rt1, _lastLavaBlockRtRef) &&
                               ReferenceEquals(rt2, _lastLavaSlopeRtRef) &&
                               ReferenceEquals(rt3, _lastLavaWaterfallRtRef);

            float[] alpha = _getLavaAlpha();
            if (alpha == null)
                return false;

            int len = alpha.Length;
            if (_lavaCacheValid && sameTargets && _lastLavaAlpha != null && _lastLavaAlpha.Length == len)
            {
                bool same = true;
                for (int i = 0; i < len; i++)
                {
                    if (alpha[i] != _lastLavaAlpha[i])
                    {
                        same = false;
                        break;
                    }
                }

                if (same)
                {
                    _savedModPassesAccum += 4;
                    return true;
                }
            }

            if (_lastLavaAlpha == null || _lastLavaAlpha.Length != len)
                _lastLavaAlpha = new float[len];

            Array.Copy(alpha, _lastLavaAlpha, len);
            _lastLavaRtRef = rt0;
            _lastLavaBlockRtRef = rt1;
            _lastLavaSlopeRtRef = rt2;
            _lastLavaWaterfallRtRef = rt3;
            _lavaCacheValid = true;
            return false;
        }

        // Luminance helpers
        private static void EnsureLumTargetsBound()
        {
            if (_lumTargetsBound || _lumPrimType == null)
                return;

            const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            var targets = new object[LumTargetFieldNames.Length];
            for (int i = 0; i < LumTargetFieldNames.Length; i++)
            {
                object val = _lumPrimType.GetField(LumTargetFieldNames[i], Flags)?.GetValue(null);
                if (val == null)
                    return;
                targets[i] = val;
            }

            _lumManagedTargets = targets;
            _lumTargetsBound = true;
        }

        private static bool ShouldSkipLumRenderTarget(RenderTarget2D rt, ICollection list, ICollection queue)
        {
            EnsureLumTargetsBound();
            bool hasItems = (list != null && list.Count > 0) || (queue != null && queue.Count > 0);

            if (_lumTargetsBound && rt != null && _getLumRawTarget != null)
            {
                for (int i = 0; i < _lumManagedTargets.Length; i++)
                {
                    if (ReferenceEquals(rt, _getLumRawTarget(_lumManagedTargets[i])))
                    {
                        int bit = 1 << i;
                        if (hasItems)
                            _lumNonEmptyMask |= bit;
                        else
                            _lumNonEmptyMask &= ~bit;
                        break;
                    }
                }
            }

            if (!IsCalamityRenderFixEnabled())
                return false;

            if (!hasItems)
            {
                _savedModPassesAccum++;
                return true;
            }
            return false;
        }

        private static bool ShouldSkipLumScaled(object managedTarget)
        {
            if (!IsCalamityRenderFixEnabled() || !_lumTargetsBound || managedTarget == null)
                return false;

            for (int i = 0; i < _lumManagedTargets.Length; i++)
            {
                if (ReferenceEquals(managedTarget, _lumManagedTargets[i]))
                {
                    if ((_lumNonEmptyMask & (1 << i)) == 0)
                    {
                        _savedModPassesAccum++;
                        return true;
                    }
                    break;
                }
            }
            return false;
        }

        // CalamityHunt helpers
        private static bool ShouldSkipHuntEdgeHighlight(object instance)
        {
            if (!IsCalamityRenderFixEnabled() || instance == null || _getHuntEdgeActive == null || _getHuntEdgeFade == null)
                return false;

            return !_getHuntEdgeActive(instance) && _getHuntEdgeFade(instance) <= 0.01f;
        }

        private static bool IsProjKindActive(int mask)
        {
            return ((_projWasActiveMask | _projSeenThisTickMask) & mask) != 0;
        }

        private static bool ShouldSkipDarkSludge()
        {
            if (!IsCalamityRenderFixEnabled() || _getHuntGlobalParticlesCount == null)
                return false;

            return !IsProjKindActive(TrackDarkSludge) && _getHuntGlobalParticlesCount() == 0;
        }

        private static bool ShouldSkipCosmosMetaball()
        {
            if (!IsCalamityRenderFixEnabled() || _getHuntCosmosParticlesCount == null)
                return false;

            return !IsProjKindActive(TrackStellarBlackHole) && _getHuntCosmosParticlesCount() == 0;
        }

        private static bool ShouldSkipShakerSludgeMetaball()
        {
            if (!IsCalamityRenderFixEnabled() || _getHuntSludgeParticlesCount == null)
                return false;

            return !IsProjKindActive(TrackDarkSludge) && _getHuntSludgeParticlesCount() == 0;
        }

        // CatalystMod helpers
        private static bool HasAnyCatalystFoam()
        {
            if (IsProjKindActive(TrackCatalystNebulaBeam))
                return true;

            if (_catalystParticlePlayerIdx < 0 || _getCatalystFoamList == null)
                return true;

            if (Main.netMode == NetmodeID.SinglePlayer)
            {
                Player p = Main.LocalPlayer;
                if (p != null && p.active && _catalystParticlePlayerIdx < p.ModPlayers.Length)
                    return (_getCatalystFoamList(p.ModPlayers[_catalystParticlePlayerIdx])?.Count ?? 0) > 0;
                return false;
            }

            for (int i = 0; i < Main.maxPlayers; i++)
            {
                Player p = Main.player[i];
                if (p != null && p.active && _catalystParticlePlayerIdx < p.ModPlayers.Length)
                {
                    if ((_getCatalystFoamList(p.ModPlayers[_catalystParticlePlayerIdx])?.Count ?? 0) > 0)
                        return true;
                }
            }
            return false;
        }

        private static bool ShouldSkipCatalystNebulaLayer(object nebLayer)
        {
            if (nebLayer == null || !IsCalamityRenderFixEnabled())
                return false;

            _catalystNebulaLayerInstance = nebLayer;

            if (_getCatalystNebParticles == null || _getCatalystNebSprites == null)
                return false;

            bool empty = (_getCatalystNebParticles(nebLayer)?.Count ?? 0) == 0 &&
                         (_getCatalystNebSprites(nebLayer)?.Count ?? 0) == 0 &&
                         !HasAnyCatalystFoam();

            if (empty)
                _savedModPassesAccum++;

            return empty;
        }

        private static bool ShouldSkipCatalystNebulaTarget(object nebMgr)
        {
            if (nebMgr == null || _getCatalystManagerLayer == null)
                return false;

            object layer = _getCatalystManagerLayer(nebMgr);
            return ShouldSkipCatalystNebulaLayer(layer);
        }

        private static bool ShouldSkipCatalystDrawProjectiles()
        {
            if (!IsCalamityRenderFixEnabled())
                return false;

            if (IsProjKindActive(TrackCatalystRocks))
                return false;

            if (_catalystNebulaLayerInstance == null)
                return false;

            return ShouldSkipCatalystNebulaLayer(_catalystNebulaLayerInstance);
        }

        // SilkyUI helpers
        private static void MarkSilkyBlurUsed()
        {
            _silkyBlurCooldown = 12;
        }

        private static bool ShouldSkipSilkyFullScreenBlur()
        {
            if (!IsCalamityRenderFixEnabled())
                return false;

            if (_silkyBlurCooldown <= 0)
            {
                _savedModPassesAccum++;
                return true;
            }

            if (_getSilkyBlurRT != null)
            {
                RenderTarget2D rt = _getSilkyBlurRT();
                uint now = Main.GameUpdateCount;
                if (rt != null && !rt.IsDisposed && !rt.IsContentLost &&
                    _lastSilkyBlurTick != uint.MaxValue &&
                    unchecked(now - _lastSilkyBlurTick) < 3u)
                {
                    _savedModPassesAccum++;
                    return true;
                }
                _lastSilkyBlurTick = now;
            }

            return false;
        }

        // WHummus / Homeward helpers
        private static bool IsTrackedSizeScalingProjectile(Projectile proj)
        {
            if (proj == null || _sizeScalingType == null)
                return true;

            if (!_sizeScalingLookupBuilt)
            {
                int count = Main.projFrames.Length;
                if (count <= 0)
                    return true;

                bool[] lookup = new bool[count];
                FieldInfo[] fields = _sizeScalingType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static);
                for (int i = 0; i < fields.Length; i++)
                {
                    if (fields[i].FieldType == typeof(int))
                    {
                        int id = (int)fields[i].GetValue(null);
                        if (id >= 0 && id < count)
                            lookup[id] = true;
                    }
                }

                _sizeScalingProjLookup = lookup;
                _sizeScalingLookupBuilt = true;
            }

            int type = proj.type;
            return (uint)type < (uint)_sizeScalingProjLookup.Length && _sizeScalingProjLookup[type];
        }

        private static ModProjectile GetCachedGelGlovePro()
        {
            if (!_gelGloveLookupDone)
            {
                if (ModLoader.TryGetMod("ThoriumMod", out Mod thorium))
                    thorium.TryFind("GelGlovePro", out _cachedGelGlovePro);
                _gelGloveLookupDone = true;
            }
            return _cachedGelGlovePro;
        }

        private static bool ShouldRunWrapDetection()
        {
            return !IsModpackMicroFixEnabled() || IsProjKindActive(TrackWrapProj);
        }

        // -------------------- Expression / Generic Builders for Internal Mod Types --------------------
        private static Func<object, int> BuildInstanceIntGetter(Type targetType, PropertyInfo prop)
        {
            try
            {
                ParameterExpression p = Expression.Parameter(typeof(object), "obj");
                UnaryExpression cast = Expression.Convert(p, targetType);
                MemberExpression access = Expression.Property(cast, prop);
                UnaryExpression toInt = Expression.Convert(access, typeof(int));
                return Expression.Lambda<Func<object, int>>(toInt, p).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static Func<object, bool> BuildInstanceBoolGetter(Type targetType, PropertyInfo prop)
        {
            try
            {
                ParameterExpression p = Expression.Parameter(typeof(object), "obj");
                UnaryExpression cast = Expression.Convert(p, targetType);
                MemberExpression access = Expression.Property(cast, prop);
                return Expression.Lambda<Func<object, bool>>(access, p).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static void EmitPassThroughSkip1ArgInt(MethodInfo method, Func<int, bool> skipPredicate)
        {
            MonoModHooks.Modify(method, il =>
            {
                var c = new ILCursor(il);
                var runOrig = c.DefineLabel();
                c.Emit(OpCodes.Ldarg_0);
                c.EmitDelegate(skipPredicate);
                c.Emit(OpCodes.Brfalse, runOrig);
                c.EmitDelegate<Action>(RecordSavedPass);
                c.Emit(OpCodes.Ret);
                c.MarkLabel(runOrig);
            });
        }

        private static Func<bool> BuildLuminanceFilterChecker(FieldInfo filtersField, Type filterType)
        {
            try
            {
                MethodInfo builder = typeof(ModpackCompatHooksSystem).GetMethod(
                    nameof(BuildLuminanceFilterCheckerGeneric),
                    BindingFlags.NonPublic | BindingFlags.Static);
                return builder?.MakeGenericMethod(filterType).Invoke(null, new object[] { filtersField, filterType }) as Func<bool>;
            }
            catch
            {
                return null;
            }
        }

        private static Func<bool> BuildLuminanceFilterCheckerGeneric<TFilter>(FieldInfo filtersField, Type filterType)
            where TFilter : class
        {
            Type dictType = typeof(Dictionary<string, TFilter>);
            Func<Dictionary<string, TFilter>> getDict = Expression.Lambda<Func<Dictionary<string, TFilter>>>(
                Expression.Convert(Expression.Field(null, filtersField), dictType)).Compile();

            PropertyInfo opacityProp = filterType.GetProperty("Opacity", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            if (opacityProp == null)
                return null;

            ParameterExpression fParam = Expression.Parameter(filterType, "f");
            Func<TFilter, float> getOpacity = Expression.Lambda<Func<TFilter, float>>(
                Expression.Property(fParam, opacityProp), fParam).Compile();

            return () =>
            {
                Dictionary<string, TFilter> dict = getDict();
                if (dict == null || dict.Count == 0)
                    return false;

                foreach (KeyValuePair<string, TFilter> kv in dict)
                {
                    TFilter filter = kv.Value;
                    if (filter != null && getOpacity(filter) > 0f)
                        return true;
                }

                return false;
            };
        }

        private static Action<object, int, int, int, int> BuildNitrateChunkHandler<TChunk>(Type chunkCollType)
            where TChunk : class
        {
            const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            PropertyInfo loadedProp = chunkCollType.GetProperty("Loaded", AnyInst);
            FieldInfo needsPopField = chunkCollType.GetField("NeedsPopulating", AnyInst);
            FieldInfo needsRePopField = chunkCollType.GetField("NeedsRePopulating", AnyInst);
            FieldInfo failedPopField = chunkCollType.GetField("FailedPopulations", AnyInst);
            MethodInfo unloadMethod = chunkCollType.GetMethod("UnloadChunk", AnyInst, null, new[] { typeof(Point) }, null);
            MethodInfo populateMethod = chunkCollType.GetMethod("PopulateChunk", AnyInst, null, new[] { typeof(Point) }, null);

            if (loadedProp == null || needsPopField == null || needsRePopField == null ||
                failedPopField == null || unloadMethod == null || populateMethod == null)
            {
                return null;
            }

            ParameterExpression selfParam = Expression.Parameter(typeof(object), "self");
            UnaryExpression castSelf = Expression.Convert(selfParam, chunkCollType);

            Func<object, Dictionary<Point, TChunk>> getLoaded = Expression.Lambda<Func<object, Dictionary<Point, TChunk>>>(
                Expression.Convert(Expression.Property(castSelf, loadedProp), typeof(Dictionary<Point, TChunk>)),
                selfParam).Compile();

            Func<object, List<Point>> getNeedsPop = Expression.Lambda<Func<object, List<Point>>>(
                Expression.Field(castSelf, needsPopField), selfParam).Compile();

            Func<object, List<Point>> getNeedsRePop = Expression.Lambda<Func<object, List<Point>>>(
                Expression.Field(castSelf, needsRePopField), selfParam).Compile();

            Func<object, Dictionary<Point, byte>> getFailedPop = Expression.Lambda<Func<object, Dictionary<Point, byte>>>(
                Expression.Field(castSelf, failedPopField), selfParam).Compile();

            ParameterExpression ptParam = Expression.Parameter(typeof(Point), "pt");
            Action<object, Point> callUnload = Expression.Lambda<Action<object, Point>>(
                Expression.Call(castSelf, unloadMethod, ptParam), selfParam, ptParam).Compile();

            Action<object, Point> callPopulate = Expression.Lambda<Action<object, Point>>(
                Expression.Call(castSelf, populateMethod, ptParam), selfParam, ptParam).Compile();

            return (self, topX, bottomX, topY, bottomY) =>
            {
                Dictionary<Point, TChunk> loaded = getLoaded(self);
                List<Point> needsPopulating = getNeedsPop(self);
                List<Point> needsRePopulating = getNeedsRePop(self);
                Dictionary<Point, byte> failedPopulations = getFailedPop(self);

                List<Point> toRemove = _nitrateRemoveKeysBuffer;
                toRemove.Clear();

                foreach (KeyValuePair<Point, TChunk> kv in loaded)
                {
                    Point key = kv.Key;
                    if ((key.X < topX || key.X > bottomX || key.Y < topY || key.Y > bottomY) &&
                        !needsPopulating.Contains(key))
                    {
                        toRemove.Add(key);
                    }
                }

                for (int i = 0; i < toRemove.Count; i++)
                {
                    Point key = toRemove[i];
                    if (loaded.ContainsKey(key))
                        callUnload(self, key);
                    loaded.Remove(key);
                    failedPopulations.Remove(key);
                }
                toRemove.Clear();

                for (int i = 0; i < needsPopulating.Count; i++)
                    callPopulate(self, needsPopulating[i]);

                for (int i = 0; i < needsPopulating.Count; i++)
                {
                    Point item = needsPopulating[i];
                    if (!needsRePopulating.Contains(item))
                        failedPopulations[item] = 6;
                }

                needsPopulating.Clear();
                needsPopulating.AddRange(needsRePopulating);
                needsRePopulating.Clear();
            };
        }

        private static void InvokeNitrateSafeRemoveChunks(object self, int topX, int bottomX, int topY, int bottomY)
        {
            _nitrateSafeRemoveChunks?.Invoke(self, topX, bottomX, topY, bottomY);
        }

        // -------------------- Calamity MiracleBlight & RendererManager Handlers --------------------
        private static bool CanUseCachedMiracleBlightParamExcluded()
        {
            return _cachedMiracleBlightExcludedNpcs != null && IsCalamityRenderFixEnabled();
        }

        private static bool CanUseCachedMiracleBlightShaderExcluded()
        {
            return _cachedMiracleBlightShaderExcluded != null && IsCalamityRenderFixEnabled();
        }

        private static bool ShouldSkipMiracleBlightShaderDraw(int npcIndex)
        {
            if (!IsCalamityRenderFixEnabled())
                return false;

            bool[] activeArr = _getDrawingMiracleBlight?.Invoke();
            if (activeArr == null || (uint)npcIndex >= (uint)activeArr.Length || !activeArr[npcIndex])
                return false;

            NPC npc = Main.npc[npcIndex];
            if (_cachedMiracleBlightShaderExcluded != null && _cachedMiracleBlightShaderExcluded.Contains(npc.type))
                return false;

            OptimizerConfig cfg = OptimizerConfig.Instance ?? ModContent.GetInstance<OptimizerConfig>();
            int maxDraws = cfg?.MaxMiracleBlightShaderDraws ?? 3;
            if (_miracleBlightRtDrawsThisFrame >= maxDraws)
                return true;

            _miracleBlightRtDrawsThisFrame++;
            return false;
        }

        private static void InvokeOrigDrawNPC(On_Main.orig_DrawNPC orig, Main self, int iNPCIndex, bool behindTiles)
        {
            orig(self, iNPCIndex, behindTiles);
        }

        private static bool ShouldSkipCalRendererAtLayer(int layer)
        {
            if (!IsCalamityRenderFixEnabled() || _getCalRenderers == null || _getCalRendererShouldDraw == null)
                return false;

            IList renderers = _getCalRenderers();
            if (renderers == null || renderers.Count == 0)
                return true;

            Func<object, int> getLayer = _getCalRendererLayer;
            for (int i = 0; i < renderers.Count; i++)
            {
                object r = renderers[i];
                if (r != null && _getCalRendererShouldDraw(r) && (getLayer == null || getLayer(r) == layer))
                    return false;
            }

            return true;
        }

        private static bool ShouldSkipCalRendererToTargets()
        {
            if (!IsCalamityRenderFixEnabled() || _getCalRenderers == null || _getCalRendererShouldDraw == null)
                return false;

            IList renderers = _getCalRenderers();
            if (renderers == null || renderers.Count == 0)
                return true;

            for (int i = 0; i < renderers.Count; i++)
            {
                object r = renderers[i];
                if (r != null && _getCalRendererShouldDraw(r))
                    return false;
            }

            return true;
        }

        // -------------------- Luminance ScreenFilter & Metaball Handlers --------------------
        private static bool ShouldSkipLumScreenFilters()
        {
            if (!IsModpackMicroFixEnabled() || _lumAnyActiveFilter == null)
                return false;

            Player local = Main.LocalPlayer;
            if (local != null && local.gravDir == -1f)
                return false;

            return !_lumAnyActiveFilter();
        }

        private static bool ShouldSkipLumMetaballs()
        {
            if (!IsModpackMicroFixEnabled() || _getLumMetaballTypes == null || _getLumMetaballShouldRender == null)
                return false;

            IList types = _getLumMetaballTypes();
            if (types == null || types.Count == 0)
                return true;

            for (int i = 0; i < types.Count; i++)
            {
                object m = types[i];
                if (m != null && _getLumMetaballShouldRender(m))
                    return false;
            }

            return true;
        }

        // -------------------- InfernumMode ScreenEffects & Overlays Handlers --------------------
        private static bool ShouldSkipInfernumEndCapture()
        {
            if (!IsModpackMicroFixEnabled() || _getInfernumBlurActive == null ||
                _getInfernumFlashActive == null || _getInfernumBarActive == null)
            {
                return false;
            }

            return !_getInfernumBlurActive() &&
                   !_getInfernumFlashActive() &&
                   !_getInfernumBarActive() &&
                   !IsProjKindActive(TrackInfernumPulseRing);
        }

        private static void InvokeOrigEndCapture(
            Terraria.Graphics.Effects.On_FilterManager.orig_EndCapture orig,
            Terraria.Graphics.Effects.FilterManager self,
            RenderTarget2D finalTexture,
            RenderTarget2D screenTarget1,
            RenderTarget2D screenTarget2,
            Color clearColor)
        {
            orig(self, finalTexture, screenTarget1, screenTarget2, clearColor);
        }

        private static bool ShouldSkipInfernumCulledProjectiles()
        {
            return IsModpackMicroFixEnabled() && !IsProjKindActive(TrackInfernumCull);
        }

        private static void RestoreAlphaBlendAfterCullSkip()
        {
            Main.spriteBatch.End();
            Main.spriteBatch.Begin(
                SpriteSortMode.Deferred,
                BlendState.AlphaBlend,
                Main.DefaultSamplerState,
                DepthStencilState.None,
                Main.Rasterizer,
                null,
                Main.GameViewMatrix.TransformationMatrix);
        }

        private static bool ShouldSkipInfernumSpecializedProjectiles()
        {
            return IsModpackMicroFixEnabled() && !IsProjKindActive(TrackInfernumSpecialized);
        }

        // -------------------- ImproveGame Blur Handlers --------------------
        private static bool OnImproveBlurRequested()
        {
            _improveBlurCooldown = 12;

            if (!IsModpackMicroFixEnabled() || _improveCapturedThisFrame)
                return false;

            if (_getImproveBlurAvailable != null && _getImproveBlurAvailable() &&
                _getImproveSingleBlur != null && _getImproveSingleBlur())
            {
                if (_getImproveBlurRT != null)
                {
                    RenderTarget2D rt = _getImproveBlurRT();
                    uint now = Main.GameUpdateCount;
                    if (rt != null && !rt.IsDisposed && !rt.IsContentLost &&
                        _lastImproveBlurTick != uint.MaxValue &&
                        unchecked(now - _lastImproveBlurTick) < 3u)
                    {
                        _savedModPassesAccum++;
                        return true;
                    }
                    _lastImproveBlurTick = now;
                }

                _callImproveWatchRT?.Invoke();
                _callImproveMakeKawaseWithRT?.Invoke(Main.screenTarget);
                return true;
            }

            return false;
        }

        private static bool ShouldSkipImproveCapture()
        {
            bool canSkip = IsModpackMicroFixEnabled() &&
                           _improveBlurCooldown <= 0 &&
                           _getImproveBlurAvailable != null && _getImproveBlurAvailable() &&
                           _getImproveSingleBlur != null && _getImproveSingleBlur();

            if (canSkip)
            {
                _improveCapturedThisFrame = false;
                return true;
            }

            _improveCapturedThisFrame = true;
            return false;
        }

        private static void InvokeOrigDrawChatBubbles(On_Main.orig_DrawPlayerChatBubbles orig, Main self)
        {
            orig(self);
        }

        private static bool ShouldSkipImproveDrawInterface()
        {
            return IsModpackMicroFixEnabled() &&
                   !_improveCapturedThisFrame &&
                   _getImproveBlurAvailable != null && _getImproveBlurAvailable() &&
                   _getImproveSingleBlur != null && _getImproveSingleBlur();
        }

        private static void InvokeOrigDrawInterface(On_Main.orig_DrawInterface orig, Main self, GameTime gameTime)
        {
            orig(self, gameTime);
        }

        // -------------------- Daybreak ItemPreRenderer Handler --------------------
        private static bool ShouldSkipDaybreakItemPreRender()
        {
            if (!IsModpackMicroFixEnabled() || Main.gameMenu || Main.gamePaused)
                return false;

            uint tick = Main.GameUpdateCount;
            if (tick == _lastItemPreRenderTick)
                return true;

            _lastItemPreRenderTick = tick;
            return false;
        }

        private static void InvokeOrigDoDraw(On_Main.orig_DoDraw orig, Main self, GameTime gameTime)
        {
            orig(self, gameTime);
        }

        // -------------------- Calamity LoopingTexture & TilePinger Handlers --------------------
        private static bool ShouldSkipCalLoopingForeground(object self)
        {
            if (self == null || !IsCalamityRenderFixEnabled() || _getLoopingDoesThisShow == null || _getLoopingIntensity == null)
                return false;

            if (_getLoopingDoesThisShow(self))
                return false;

            float intensity = _getLoopingIntensity(self);
            if (intensity > 0.002f)
                return false;

            if (_nuclearTorrentType != null && self.GetType() == _nuclearTorrentType && _getNuclearRaindrops != null)
            {
                IList drops = _getNuclearRaindrops();
                if (drops != null && drops.Count > 0)
                    return false;
            }

            _setLoopingIntensity?.Invoke(self, 0f);
            _savedModPassesAccum++;
            return true;
        }

        private static bool ShouldSkipCalTilePinger()
        {
            if (!IsCalamityRenderFixEnabled() || _getWulfrumPingTimer == null)
                return false;

            if (_getWulfrumPingTimer() > 0)
                return false;

            if (_getBurrowerPingInstance != null && _getBurrowerPingActive != null)
            {
                object burrower = _getBurrowerPingInstance();
                if (burrower != null && _getBurrowerPingActive(burrower))
                    return false;
            }

            IDictionary solid = _getTilePingerSolidDict?.Invoke();
            IDictionary nonSolid = _getTilePingerNonSolidDict?.Invoke();
            if ((solid != null && solid.Count > 0) || (nonSolid != null && nonSolid.Count > 0))
                _callTilePingerClear?.Invoke();

            _savedModPassesAccum++;
            return true;
        }

        // -------------------- NoxusBoss RenderTarget Handlers --------------------
        private static void MarkNoxusPlayerPostFxActive()
        {
            _noxusPlayerPostFxTicks = 4;
        }

        private static bool ShouldSkipNoxusPlayerPostFx()
        {
            if (!IsModpackMicroFixEnabled() || _noxusPlayerPostFxTicks > 0)
                return false;

            IDictionary finalTargets = _getNoxusFinalPlayerTargets?.Invoke();
            if (finalTargets != null && finalTargets.Count > 0)
                finalTargets.Clear();

            _savedModPassesAccum++;
            return true;
        }

        private static bool ShouldSkipNoxusGenesisGrassTarget()
        {
            if (!IsModpackMicroFixEnabled() || Main.gameMenu || _noxusMod == null)
                return false;

            if (_noxusGenesisGrassTileType < 0)
            {
                _noxusGenesisGrassTileType = _noxusMod.TryFind<ModTile>("GenesisGrass", out ModTile gt) ? gt.Type : 0;
            }

            int tileType = _noxusGenesisGrassTileType;
            if (tileType <= 0)
                return false;

            uint now = Main.GameUpdateCount;
            if (Vector2.DistanceSquared(Main.screenPosition, _lastGenesisScanPos) > 64f * 64f ||
                unchecked(now - _lastGenesisScanTick) >= 15u)
            {
                _lastGenesisScanPos = Main.screenPosition;
                _lastGenesisScanTick = now;

                int left = Math.Clamp((int)(Main.screenPosition.X / 16f) - 2, 0, Main.maxTilesX - 1);
                int right = Math.Clamp((int)((Main.screenPosition.X + Main.screenWidth) / 16f) + 2, 0, Main.maxTilesX - 1);
                int top = Math.Clamp((int)(Main.screenPosition.Y / 16f) - 2, 0, Main.maxTilesY - 1);
                int bottom = Math.Clamp((int)((Main.screenPosition.Y + Main.screenHeight) / 16f) + 2, 0, Main.maxTilesY - 1);

                bool found = false;
                for (int i = left; i <= right && !found; i++)
                {
                    for (int j = top; j <= bottom; j++)
                    {
                        Tile t = Main.tile[i, j];
                        if (t.HasTile && t.TileType == tileType)
                        {
                            found = true;
                            break;
                        }
                    }
                }
                _genesisGrassVisible = found;
            }

            if (!_genesisGrassVisible)
            {
                if (_genesisGrassNeedsClear)
                {
                    _genesisGrassNeedsClear = false;
                    return false;
                }
                _savedModPassesAccum++;
                return true;
            }

            _genesisGrassNeedsClear = true;
            return false;
        }

        // -------------------- RagnarokMod / ImproveGame Common / ThoriumMod Hooks --------------------
        private static void TryHookRagnarokRenderSystems(Mod ragnarok)
        {
            Assembly ragAsm = ragnarok?.Code;
            if (ragAsm == null)
                return;

            try
            {
                if (ragnarok.TryFind<ModProjectile>("ScourgesFretsWorm", out ModProjectile wormProj))
                    RagnarokScourgesWormType = wormProj.Type;

                Type wormLayerType = ragAsm.GetType("RagnarokMod.Projectiles.Riffs.ScourgesFretsWormFrontLayer");
                MethodInfo drawWorm = wormLayerType?.GetMethod("DrawWormFrontLayer", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (drawWorm != null && RagnarokScourgesWormType > 0)
                {
                    EmitPassThroughSkip0Arg(drawWorm, ShouldSkipRagnarokWormFrontLayer);
                }
            }
            catch { }
        }

        private static void TryHookImproveGameCommon(Mod improveGame)
        {
            Assembly improveAsm = improveGame?.Code;
            if (improveAsm == null)
                return;

            const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            try
            {
                Type cfgType = improveAsm.GetType("ImproveGame.Common.Configs.ImproveConfigs");
                if (cfgType != null)
                {
                    PropertyInfo instProp = cfgType.GetProperty("Instance", AnyStatic);
                    FieldInfo svField = cfgType.GetField("SuperVault", AnyInst);
                    if (instProp != null && svField != null)
                    {
                        MemberExpression instExpr = Expression.Property(null, instProp);
                        _getImproveSuperVaultEnabled = Expression.Lambda<Func<bool>>(
                            Expression.Condition(
                                Expression.Equal(instExpr, Expression.Constant(null, cfgType)),
                                Expression.Constant(false),
                                Expression.Field(instExpr, svField))
                        ).Compile();
                    }
                }

                if (improveGame.TryFind<ModPlayer>("DataPlayer", out ModPlayer dataPlayer))
                {
                    _improveDataPlayerIdx = dataPlayer.Index;
                    FieldInfo svItemsField = dataPlayer.GetType().GetField("SuperVault", AnyInst);
                    if (svItemsField != null)
                    {
                        ParameterExpression pMp = Expression.Parameter(typeof(ModPlayer), "mp");
                        _getImproveSuperVaultItems = Expression.Lambda<Func<ModPlayer, Item[]>>(
                            Expression.Field(Expression.Convert(pMp, dataPlayer.GetType()), svItemsField), pMp).Compile();
                    }
                }

                // 1. InfoAccessoryHelper.UpdateEquips: eliminate MyUtils.GetAllInventoryItemsList(Player, "inv void") per tick.
                Type infoAccType = improveAsm.GetType("ImproveGame.Content.Functions.MinorPatches+InfoAccessoryHelper");
                MethodInfo infoUpdEquips = infoAccType?.GetMethod("UpdateEquips", AnyInst, null, Type.EmptyTypes, null);
                if (infoUpdEquips != null)
                {
                    MonoModHooks.Modify(infoUpdEquips, il =>
                    {
                        var c = new ILCursor(il);
                        var runOrig = c.DefineLabel();
                        c.Emit(OpCodes.Ldarg_0);
                        c.EmitDelegate<Func<ModPlayer, bool>>(TryFastImproveInfoAccessoryUpdateEquips);
                        c.Emit(OpCodes.Brfalse, runOrig);
                        c.Emit(OpCodes.Ret);
                        c.MarkLabel(runOrig);
                    });
                    ActiveHooksCount++;
                }

                // 2. PlayerUpdater.UpdateHasItemLists: eliminate 2 Dict + 2 List + 2 string + 3 LINQ allocs per tick.
                Type updaterType = improveAsm.GetType("ImproveGame.Core.PlayerUpdater");
                Type existItemsType = improveAsm.GetType("ImproveGame.Core.CurrentFrameProperties+ExistItems");
                Type itemStackType = improveAsm.GetType("ImproveGame.Core.ItemTotalStack");
                Type containerIface = improveAsm.GetType("ImproveGame.UI.ItemContainer.IItemContainer");
                MethodInfo updMethod = updaterType?.GetMethod("UpdateHasItemLists", AnyInst, null, Type.EmptyTypes, null);
                if (updaterType != null && existItemsType != null && itemStackType != null && containerIface != null && updMethod != null)
                {
                    MethodInfo builder = typeof(ModpackCompatHooksSystem).GetMethod(
                        nameof(BuildImprovePlayerUpdaterGeneric),
                        BindingFlags.NonPublic | BindingFlags.Static);
                    _improveFastUpdateHasItemLists = builder?.MakeGenericMethod(itemStackType)
                        .Invoke(null, new object[] { updaterType, existItemsType, itemStackType, containerIface }) as Action<ModPlayer>;

                    if (_improveFastUpdateHasItemLists != null)
                    {
                        MonoModHooks.Modify(updMethod, il =>
                        {
                            var c = new ILCursor(il);
                            var runOrig = c.DefineLabel();
                            c.Emit(OpCodes.Ldarg_0);
                            c.EmitDelegate<Func<ModPlayer, bool>>(TryFastImprovePlayerUpdater);
                            c.Emit(OpCodes.Brfalse, runOrig);
                            c.Emit(OpCodes.Ret);
                            c.MarkLabel(runOrig);
                        });
                        ActiveHooksCount++;
                    }
                }
            }
            catch { }
        }

        private delegate void AccumulateStackDelegate<T>(ref T entry, int addStack);

        private static Action<ModPlayer> BuildImprovePlayerUpdaterGeneric<TStack>(
            Type updaterType,
            Type existItemsType,
            Type itemStackType,
            Type containerIface)
        {
            const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            FieldInfo selfInvField = updaterType.GetField("InventoryCount", AnyInst);
            FieldInfo mainInvField = existItemsType.GetField("InventoryCount", AnyStatic);
            FieldInfo mainBanksField = existItemsType.GetField("BanksCount", AnyStatic);
            FieldInfo mainBagField = existItemsType.GetField("BigBagCount", AnyStatic);
            FieldInfo numField = itemStackType.GetField("Number", AnyInst);
            ConstructorInfo stackCtor = itemStackType.GetConstructor(new[] { typeof(Item) });
            PropertyInfo containerProp = containerIface.GetProperty("ItemContainer", AnyInst);

            if (selfInvField == null || mainInvField == null || mainBanksField == null || mainBagField == null ||
                numField == null || stackCtor == null || containerProp == null)
            {
                return null;
            }

            ParameterExpression pMp = Expression.Parameter(typeof(ModPlayer), "mp");
            Func<ModPlayer, Dictionary<int, TStack>> getSelfInv = Expression.Lambda<Func<ModPlayer, Dictionary<int, TStack>>>(
                Expression.Field(Expression.Convert(pMp, updaterType), selfInvField), pMp).Compile();

            Dictionary<int, TStack> mainInv = mainInvField.GetValue(null) as Dictionary<int, TStack>;
            Dictionary<int, TStack> mainBanks = mainBanksField.GetValue(null) as Dictionary<int, TStack>;
            Dictionary<int, TStack> mainBag = mainBagField.GetValue(null) as Dictionary<int, TStack>;
            if (mainInv == null || mainBanks == null || mainBag == null)
                return null;

            ParameterExpression pItem = Expression.Parameter(typeof(Item), "item");
            Func<Item, TStack> createStack = Expression.Lambda<Func<Item, TStack>>(
                Expression.New(stackCtor, pItem), pItem).Compile();

            ParameterExpression pRef = Expression.Parameter(itemStackType.MakeByRefType(), "entry");
            ParameterExpression pAdd = Expression.Parameter(typeof(int), "add");
            AccumulateStackDelegate<TStack> addStack = Expression.Lambda<AccumulateStackDelegate<TStack>>(
                Expression.AddAssign(Expression.Field(pRef, numField), pAdd), pRef, pAdd).Compile();

            ParameterExpression pModItem = Expression.Parameter(typeof(ModItem), "mi");
            Func<ModItem, List<Item>> getContainerItems = Expression.Lambda<Func<ModItem, List<Item>>>(
                Expression.Condition(
                    Expression.TypeIs(pModItem, containerIface),
                    Expression.Property(Expression.Convert(pModItem, containerIface), containerProp),
                    Expression.Constant(null, typeof(List<Item>))),
                pModItem).Compile();

            void CountArray(Item[] arr, Dictionary<int, TStack> dict)
            {
                if (arr == null)
                    return;
                for (int i = 0; i < arr.Length; i++)
                {
                    Item item = arr[i];
                    if (item == null || item.IsAir)
                        continue;

                    if (item.ModItem != null)
                    {
                        List<Item> inner = getContainerItems(item.ModItem);
                        if (inner != null)
                        {
                            for (int j = 0; j < inner.Count; j++)
                            {
                                Item sub = inner[j];
                                if (sub == null || sub.IsAir)
                                    continue;
                                ref TStack subEntry = ref CollectionsMarshal.GetValueRefOrAddDefault(dict, sub.type, out bool subExists);
                                if (subExists)
                                    addStack(ref subEntry, sub.stack);
                                else
                                    subEntry = createStack(sub);
                            }
                        }
                    }

                    ref TStack entry = ref CollectionsMarshal.GetValueRefOrAddDefault(dict, item.type, out bool exists);
                    if (exists)
                        addStack(ref entry, item.stack);
                    else
                        entry = createStack(item);
                }
            }

            return mp =>
            {
                Player player = mp.Player;
                Dictionary<int, TStack> invCount = getSelfInv(mp);
                invCount.Clear();
                CountArray(player.inventory, invCount);

                if (Main.myPlayer != player.whoAmI)
                    return;

                mainInv.Clear();
                mainBanks.Clear();
                mainBag.Clear();

                foreach (KeyValuePair<int, TStack> kv in invCount)
                    mainInv[kv.Key] = kv.Value;

                // BanksCount = "inv mod" ignored => piggy, safe, forge, void
                CountArray(player.bank?.item, mainBanks);
                CountArray(player.bank2?.item, mainBanks);
                CountArray(player.bank3?.item, mainBanks);
                CountArray(player.bank4?.item, mainBanks);

                // BigBagCount = "inv portable" ignored => SuperVault when enabled
                if (_getImproveSuperVaultEnabled != null && _getImproveSuperVaultEnabled() &&
                    _improveDataPlayerIdx >= 0 && _getImproveSuperVaultItems != null &&
                    _improveDataPlayerIdx < player.ModPlayers.Length)
                {
                    CountArray(_getImproveSuperVaultItems(player.ModPlayers[_improveDataPlayerIdx]), mainBag);
                }
            };
        }

        private static bool TryFastImprovePlayerUpdater(ModPlayer mp)
        {
            if (!IsModpackMicroFixEnabled() || _improveFastUpdateHasItemLists == null || mp == null)
                return false;

            _improveFastUpdateHasItemLists(mp);
            return true;
        }

        private static bool TryFastImproveInfoAccessoryUpdateEquips(ModPlayer mp)
        {
            if (!IsModpackMicroFixEnabled() || mp == null)
                return false;

            Player player = mp.Player;
            if (player.whoAmI != Main.myPlayer)
                return true;

            void ScanArray(Item[] arr)
            {
                if (arr == null)
                    return;
                for (int i = 0; i < arr.Length; i++)
                {
                    Item item = arr[i];
                    if (item != null && !item.IsAir && item.type != ItemID.EncumberingStone)
                    {
                        ItemLoader.UpdateInventory(item, player);
                        player.RefreshInfoAccsFromItemType(item);
                        player.RefreshMechanicalAccsFromItemType(item.type);
                    }
                }
            }

            ScanArray(player.bank?.item);
            ScanArray(player.bank2?.item);
            ScanArray(player.bank3?.item);
            if (_getImproveSuperVaultEnabled != null && _getImproveSuperVaultEnabled() &&
                _improveDataPlayerIdx >= 0 && _getImproveSuperVaultItems != null &&
                _improveDataPlayerIdx < player.ModPlayers.Length)
            {
                ScanArray(_getImproveSuperVaultItems(player.ModPlayers[_improveDataPlayerIdx]));
            }

            return true;
        }

        private static void TryHookThoriumCommon(Assembly thorAsm)
        {
            if (thorAsm == null)
                return;

            const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            try
            {
                Type thorPlayerType = thorAsm.GetType("ThoriumMod.ThoriumPlayer");
                Type birdFeederType = thorAsm.GetType("ThoriumMod.Items.Donate.BirdFeeder");
                Type birdFeederTileType = thorAsm.GetType("ThoriumMod.Tiles.BirdFeederTile");
                MethodInfo getBirdPossible = thorPlayerType?.GetMethod("GetBirdFeederSeedPossible", AnyInst, null, Type.EmptyTypes, null);

                if (birdFeederType != null && birdFeederTileType != null && getBirdPossible != null)
                {
                    _getThoriumBirdFeederItems = BuildStaticGetter<ICollection<int>>(birdFeederType, "IsBirdFeeder");
                    _getThoriumBirdFeederTEs = BuildStaticGetter<ICollection<int>>(birdFeederTileType, "IsBirdFeederTileEntity");
                    if (_getThoriumBirdFeederItems != null && _getThoriumBirdFeederTEs != null)
                    {
                        MonoModHooks.Modify(getBirdPossible, il =>
                        {
                            var c = new ILCursor(il);
                            var runOrig = c.DefineLabel();
                            c.EmitDelegate<Func<bool>>(IsModpackMicroFixEnabled);
                            c.Emit(OpCodes.Brfalse, runOrig);
                            c.Emit(OpCodes.Ldarg_0);
                            c.EmitDelegate<Func<ModPlayer, bool>>(FastThoriumGetBirdFeederSeedPossible);
                            c.Emit(OpCodes.Ret);
                            c.MarkLabel(runOrig);
                        });
                        ActiveHooksCount++;
                    }
                }
            }
            catch { }
        }

        private static bool FastThoriumGetBirdFeederSeedPossible(ModPlayer mp)
        {
            if (_cachedThoriumBirdFeederTEs == null && _getThoriumBirdFeederTEs?.Invoke() is HashSet<int> teSet)
                _cachedThoriumBirdFeederTEs = teSet;
            if (_cachedThoriumBirdFeederItems == null && _getThoriumBirdFeederItems?.Invoke() is HashSet<int> itemSet)
                _cachedThoriumBirdFeederItems = itemSet;

            if (_cachedThoriumBirdFeederTEs != null)
            {
                foreach (Terraria.DataStructures.TileEntity te in Terraria.DataStructures.TileEntity.ByID.Values)
                {
                    if (_cachedThoriumBirdFeederTEs.Contains(te.type))
                        return true;
                }
            }

            if (_cachedThoriumBirdFeederItems != null && mp?.Player?.inventory != null)
            {
                Item[] inv = mp.Player.inventory;
                for (int i = 0; i < inv.Length; i++)
                {
                    Item item = inv[i];
                    if (item != null && item.stack > 0 && _cachedThoriumBirdFeederItems.Contains(item.type))
                        return true;
                }
            }

            return false;
        }

        // -------------------- CalamityPlayer Fast-Path Handlers --------------------
        private static void EnsureCalBackpackCacheBuilt()
        {
            if (_calBackpackCacheBuilt || _calamityMod == null)
                return;

            _calBackpackCacheBuilt = true;
            int itemCount = ItemLoader.ItemCount;
            if (itemCount <= 0)
                return;

            var isBackpack = new bool[itemCount];
            var texArr = new Texture2D[itemCount];
            (string itemName, string texPath)[] entries =
            {
                ("FlurrystormCannon", "CalamityMod/CalPlayer/DrawLayers/Backpack_FlurrystormCannon"),
                ("BlightSpewer", "CalamityMod/CalPlayer/DrawLayers/Backpack_BlightSpewer"),
                ("HavocsBreath", "CalamityMod/CalPlayer/DrawLayers/Backpack_HavocsBreath"),
                ("SparkSpreader", "CalamityMod/CalPlayer/DrawLayers/Backpack_SparkSpreader"),
                ("HalleysInferno", "CalamityMod/CalPlayer/DrawLayers/Backpack_HalleysInferno"),
                ("CleansingBlaze", "CalamityMod/CalPlayer/DrawLayers/Backpack_CleansingBlaze"),
                ("ChromaticEruption", "CalamityMod/CalPlayer/DrawLayers/Backpack_ElementalEruption"),
                ("DeadSunsWind", "CalamityMod/CalPlayer/DrawLayers/Backpack_DeadSunsWind"),
                ("Meowthrower", "CalamityMod/CalPlayer/DrawLayers/Backpack_Meowthrower"),
                ("OverloadedBlaster", "CalamityMod/CalPlayer/DrawLayers/Backpack_OverloadedBlaster"),
                ("WildfireBloom", "CalamityMod/CalPlayer/DrawLayers/Backpack_WildfireBloom"),
                ("Photoviscerator", "CalamityMod/CalPlayer/DrawLayers/Backpack_Photoviscerator"),
                ("Shadethrower", "CalamityMod/CalPlayer/DrawLayers/Backpack_Shadethrower"),
                ("BloodBoiler", "CalamityMod/CalPlayer/DrawLayers/Backpack_BloodBoiler"),
                ("PristineFury", "CalamityMod/CalPlayer/DrawLayers/Backpack_PristineFury"),
                ("AuroraBlazer", "CalamityMod/CalPlayer/DrawLayers/Backpack_AuroraBlazer"),
                ("PurgeGuzzler", "CalamityMod/CalPlayer/DrawLayers/Backpack_PurgeGuzzler")
            };

            for (int i = 0; i < entries.Length; i++)
            {
                if (_calamityMod.TryFind<ModItem>(entries[i].itemName, out ModItem mi))
                {
                    int id = mi.Type;
                    if ((uint)id < (uint)texArr.Length)
                    {
                        isBackpack[id] = true;
                        Texture2D tex = ModContent.Request<Texture2D>(entries[i].texPath, AssetRequestMode.ImmediateLoad).Value;
                        texArr[id] = tex;
                        if (entries[i].itemName == "Photoviscerator")
                            _calPhotovisceratorId = id;
                    }
                }
            }

            _calPlaguebringerTex = ModContent.Request<Texture2D>("CalamityMod/Items/Armor/Plaguebringer/PlaguebringerCarapace_Back", AssetRequestMode.ImmediateLoad).Value;
            _calIsBackpackItem = isBackpack;
            _calBackpackTexByItemId = texArr;
        }

        private static bool TryFastCalModifyDrawInfo(ModPlayer calPlayer, ref PlayerDrawSet drawInfo)
        {
            if (!IsModpackMicroFixEnabled())
                return false;

            if (drawInfo.shadow != 0f)
                return true;

            Player drawPlayer = drawInfo.drawPlayer;
            Item heldItem = drawPlayer.HeldItem;
            if (drawPlayer.frozen || (!heldItem.IsAir && heldItem.type <= ItemID.None) || drawPlayer.dead ||
                (drawPlayer.wet && heldItem.noWet) || (drawPlayer.wings != 0 && drawPlayer.velocity.Y != 0f))
            {
                return true;
            }

            EnsureCalBackpackCacheBuilt();
            if (_calBackpackTexByItemId == null || _calIsBackpackItem == null || _getCalPlaguebringerCarapace == null)
                return false;

            int heldType = heldItem.type;
            bool matchesBackpack = (uint)heldType < (uint)_calIsBackpackItem.Length && _calIsBackpackItem[heldType];
            Texture2D tex = matchesBackpack ? _calBackpackTexByItemId[heldType] : null;
            if (matchesBackpack && tex == null)
                return false;
            bool isPhotoviscerator = matchesBackpack && heldType == _calPhotovisceratorId;

            if (!matchesBackpack)
            {
                if (!drawPlayer.TryGetModPlayer(out ModPlayer _)) // safety: drawPlayer's CalamityPlayer
                    return false;
                if (calPlayer.Player != drawPlayer)
                {
                    if ((uint)calPlayer.Index >= (uint)drawPlayer.ModPlayers.Length)
                        return false;
                    if (!_getCalPlaguebringerCarapace(drawPlayer.ModPlayers[calPlayer.Index]))
                        return true;
                }
                else if (!_getCalPlaguebringerCarapace(calPlayer))
                {
                    return true;
                }

                tex = _calPlaguebringerTex;
            }

            if (tex != null)
            {
                SpriteEffects fx = calPlayer.Player.direction == -1 ? SpriteEffects.FlipHorizontally : SpriteEffects.None;
                int offset = isPhotoviscerator ? 16 : 9;
                Vector2 pos = new Vector2(
                    (int)(drawPlayer.position.X - Main.screenPosition.X + drawPlayer.width * 0.5f - offset * drawPlayer.direction) - 4f * drawPlayer.direction,
                    (int)(drawPlayer.position.Y - Main.screenPosition.Y + drawPlayer.height * 0.5f + 2f * drawPlayer.gravDir - 8f * drawPlayer.gravDir + drawPlayer.gfxOffY));

                DrawData data = new DrawData(
                    tex,
                    pos,
                    new Rectangle(0, 0, tex.Width, tex.Height),
                    drawInfo.colorArmorBody,
                    drawPlayer.bodyRotation,
                    new Vector2(tex.Width * 0.5f, tex.Height * 0.5f),
                    1f,
                    fx,
                    0f);
                drawInfo.DrawDataCache.Add(data);
            }

            return true;
        }

        private static bool ShouldRunViridVanguardScan()
        {
            return !IsModpackMicroFixEnabled() || IsProjKindActive(TrackViridVanguard);
        }

        private static bool TryClearCalDodgeEffects(ModPlayer calPlayer)
        {
            if (!IsModpackMicroFixEnabled() || _getCalDodgeEffects == null || calPlayer == null)
                return false;

            IList list = _getCalDodgeEffects(calPlayer);
            if (list == null)
                return false;

            if (list.Count > 0)
                list.Clear();
            return true;
        }

        private static bool ShouldCheckCalDemonAltar(ModPlayer calPlayer)
        {
            if (!IsModpackMicroFixEnabled() || _getCalDemonAltarCooldown == null || calPlayer == null)
                return true;

            Player p = calPlayer.Player;
            return p.adjTile[TileID.DemonAltar] && p.miscCounter % 30 == 0 && _getCalDemonAltarCooldown(calPlayer) <= 0;
        }

        // -------------------- CatalystMod / RagnarokMod / Infernum Extra Handlers --------------------
        private static bool ShouldSkipCatalystDrawPlayersAfter()
        {
            if (!IsCalamityRenderFixEnabled() || IsProjKindActive(TrackCatalystPostDrawPlr))
                return false;

            return (_getCatalystPostDrawParticles?.Invoke()?.Count ?? 1) == 0;
        }

        private static bool ShouldSkipCatalystSinglePlayerFoam(Player player)
        {
            if (!IsCalamityRenderFixEnabled() || IsProjKindActive(TrackCatalystNebulaBeam))
                return false;

            if (_catalystParticlePlayerIdx < 0 || _getCatalystFoamList == null || player == null)
                return false;

            if ((uint)_catalystParticlePlayerIdx >= (uint)player.ModPlayers.Length)
                return false;

            return (_getCatalystFoamList(player.ModPlayers[_catalystParticlePlayerIdx])?.Count ?? 0) == 0;
        }

        private static bool ShouldSkipRagnarokWormFrontLayer()
        {
            return IsCalamityRenderFixEnabled() && !IsProjKindActive(TrackRagnarokWorm);
        }

        private static bool ShouldSkipInfernumAboveWater()
        {
            return IsCalamityRenderFixEnabled() && !IsProjKindActive(TrackInfernumAboveWater);
        }

        private static bool ShouldSkipInfernumAewPostDraw()
        {
            if (!IsCalamityRenderFixEnabled())
                return false;

            if (IsProjKindActive(TrackInfernumAboveWater) || _getInfernumShadowProjsExist())
                return false;

            if ((_getInfernumTopOfBlur()?.Count ?? 1) > 0 ||
                (_getInfernumTopOfBlurAdd()?.Count ?? 1) > 0 ||
                (_getInfernumAewEyesCache()?.Count ?? 1) > 0 ||
                (_getInfernumPortalCache()?.Count ?? 1) > 0)
            {
                return false;
            }

            if (_infernumWyrmNpcType > 0 && NPC.AnyNPCs(_infernumWyrmNpcType))
                return false;

            if (Main.GameUpdateCount % 10 == 0)
                _callInfernumDefineCrystals?.Invoke();

            return (_getInfernumCrystalCache()?.Count ?? 1) == 0;
        }

        private static void UpdateInfernumCelestialCache()
        {
            if (_getInfernumCelestialNotInSky == null || !_getInfernumCelestialNotInSky() || _stolenCelestialProjType <= 0)
            {
                _hasCachedStolenCelestial = false;
                return;
            }

            for (int i = 0; i < Main.maxProjectiles; i++)
            {
                Projectile p = Main.projectile[i];
                if (p.active && p.type == _stolenCelestialProjType)
                {
                    _cachedStolenCenter = p.Center;
                    _cachedStolenTimeLeft = p.timeLeft;
                    _hasCachedStolenCelestial = true;
                    return;
                }
            }

            _hasCachedStolenCelestial = false;
        }

        private static void FastInfernumActLikeNoMoon(
            On_TileLightScanner.orig_GetTileLight orig,
            TileLightScanner self,
            int x,
            int y,
            out Vector3 outputColor)
        {
            orig(self, x, y, out outputColor);
            if (_getInfernumCelestialNotInSky != null && _getInfernumCelestialNotInSky() && _hasCachedStolenCelestial)
            {
                float dist = Vector2.Distance(Utils.ToWorldCoordinates(new Vector2(x, y), 8f, 8f), _cachedStolenCenter);
                float lerpVal = Utils.GetLerpValue(1200f, 720f, dist, true);
                float fade = Utils.GetLerpValue(90f, 8f, _cachedStolenTimeLeft, true) *
                             Utils.GetLerpValue(72000f, 71960f, _cachedStolenTimeLeft, true);
                lerpVal = MathHelper.Lerp(lerpVal, 1f, fade);
                outputColor *= lerpVal;
            }
        }

        // -------------------- ContinentOfJourney WeatherVisualOverlay --------------------
        private static Vector2[] BuildCircleVectors(int count, float radius)
        {
            var arr = new Vector2[count];
            float step = (float)(Math.PI * 2.0 / count);
            for (int i = 0; i < count; i++)
            {
                float ang = step * i;
                arr[i] = new Vector2(MathF.Cos(ang) * radius, MathF.Sin(ang) * radius);
            }
            return arr;
        }

        private static float[] BuildCircleAngles(int count)
        {
            var arr = new float[count];
            float step = (float)(Math.PI * 2.0 / count);
            for (int i = 0; i < count; i++)
                arr[i] = step * i;
            return arr;
        }

        private static void TryHookContinentOfJourneyWeather(Mod cojMod)
        {
            Assembly cojAsm = cojMod?.Code;
            if (cojAsm == null)
                return;

            const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            try
            {
                Type overlayType = cojAsm.GetType("ContinentOfJourney.Weather.WeatherVisualOverlay");
                MethodInfo drawMi = overlayType?.GetMethod("Draw", AnyInst, null, new[] { typeof(PlayerDrawSet).MakeByRefType() }, null);
                if (drawMi == null)
                    return;

                Type mainType = cojAsm.GetType("ContinentOfJourney.ContinentOfJourney");
                Type cfgType = cojAsm.GetType("ContinentOfJourney.CoJConfigs");
                Type clientCfgType = cojAsm.GetType("ContinentOfJourney.CoJConfigsClient");
                Type weatherBaseType = cojAsm.GetType("ContinentOfJourney.Weather.HJWeatherBase");
                if (mainType == null || cfgType == null || clientCfgType == null || weatherBaseType == null)
                    return;

                FieldInfo cfgField = mainType.GetField("Config", AnyStatic);
                FieldInfo clientCfgField = mainType.GetField("ClientConfig", AnyStatic);
                FieldInfo starTexField = mainType.GetField("StarTexture", AnyStatic);
                FieldInfo disableWeatherField = cfgType.GetField("DisableWeather", AnyInst);
                FieldInfo overlayAlphaField = clientCfgType.GetField("WeatherVisualOverlayAlpha", AnyInst);

                FieldInfo sunPosField = weatherBaseType.GetField("sunPos", AnyStatic);
                FieldInfo coldField = weatherBaseType.GetField("coldOpacity", AnyStatic);
                FieldInfo knifeField = weatherBaseType.GetField("knifeOpacity", AnyStatic);
                FieldInfo oxygenField = weatherBaseType.GetField("oxygenOpacity", AnyStatic);

                if (cfgField == null || clientCfgField == null || starTexField == null ||
                    disableWeatherField == null || overlayAlphaField == null ||
                    sunPosField == null || coldField == null || knifeField == null || oxygenField == null)
                {
                    return;
                }

                MemberExpression cfgExpr = Expression.Field(null, cfgField);
                _getCojDisableWeather = Expression.Lambda<Func<bool>>(
                    Expression.Condition(
                        Expression.Equal(cfgExpr, Expression.Constant(null, cfgType)),
                        Expression.Constant(false),
                        Expression.Field(cfgExpr, disableWeatherField))
                ).Compile();

                MemberExpression clientCfgExpr = Expression.Field(null, clientCfgField);
                _getCojWeatherAlpha = Expression.Lambda<Func<float>>(
                    Expression.Condition(
                        Expression.Equal(clientCfgExpr, Expression.Constant(null, clientCfgType)),
                        Expression.Constant(0f),
                        Expression.Field(clientCfgExpr, overlayAlphaField))
                ).Compile();

                _getCojSunPos = Expression.Lambda<Func<Vector2>>(Expression.Field(null, sunPosField)).Compile();
                _getCojColdOpacity = Expression.Lambda<Func<float>>(Expression.Field(null, coldField)).Compile();
                _getCojKnifeOpacity = Expression.Lambda<Func<float>>(Expression.Field(null, knifeField)).Compile();
                _getCojOxygenOpacity = Expression.Lambda<Func<float>>(Expression.Field(null, oxygenField)).Compile();
                _getCojStarTexture = Expression.Lambda<Func<Texture2D>>(Expression.Field(null, starTexField)).Compile();

                MonoModHooks.Add(drawMi, (OrigPlayerDrawLayerDraw orig, object self, ref PlayerDrawSet drawInfo) =>
                {
                    if (!IsModpackMicroFixEnabled() || Main.netMode == 2 || Main.gameMenu)
                    {
                        orig(self, ref drawInfo);
                        return;
                    }

                    if (_getCojDisableWeather())
                        return;

                    Player dp = drawInfo.drawPlayer;
                    if (dp == null || Main.myPlayer != dp.whoAmI || drawInfo.shadow != 0f ||
                        Main.screenPosition.Y > Main.worldSurface * 16.0)
                    {
                        return;
                    }

                    float alpha = _getCojWeatherAlpha();
                    if (alpha <= 0f)
                        return;

                    EnsureCojSkiesBound(cojAsm);
                    if (!_cojSkiesBound)
                    {
                        orig(self, ref drawInfo);
                        return;
                    }

                    if (_getCojHotOpacity() > 0f || _getCojTyphoonOpacity() > 0f || _getCojNuclearOpacity() > 0f ||
                        _getCojColdOpacity() > 0f || _getCojKnifeOpacity() > 0f || _getCojOxygenOpacity() > 0f)
                    {
                        orig(self, ref drawInfo);
                        return;
                    }

                    if (!Main.dayTime)
                        return;

                    float clearOpacity = _getCojClearOpacity();
                    if (clearOpacity <= 0f)
                        return;

                    if (_cojGiantLightAsset == null)
                        _cojGiantLightAsset = ModContent.Request<Texture2D>("ContinentOfJourney/Images/GiantLight", AssetRequestMode.ImmediateLoad);
                    if (_cojGreatBlastAsset == null)
                        _cojGreatBlastAsset = ModContent.Request<Texture2D>("ContinentOfJourney/Images/GreatBlast_Additive", AssetRequestMode.ImmediateLoad);

                    Texture2D giantLight = _cojGiantLightAsset.Value;
                    Texture2D greatBlast = _cojGreatBlastAsset.Value;
                    Texture2D starTex = _getCojStarTexture();
                    if (giantLight == null || greatBlast == null || starTex == null)
                    {
                        orig(self, ref drawInfo);
                        return;
                    }

                    float distToSurface = (float)Main.worldSurface * 16f - Main.screenPosition.Y;
                    float op = clearOpacity * (float)Math.Sin(Main.time * Math.PI / 54000.0) * Math.Clamp(distToSurface / 1000f, 0f, 1f) * 0.8f;
                    if (op <= 0f)
                        return;

                    float scaleAlpha = op * alpha;
                    Color baseYellow = new Color(255, 255, 0, 0);
                    Vector2 sunPos = _getCojSunPos();
                    Vector2 center = new Vector2(Main.screenWidth * 0.5f, Main.screenHeight * 0.5f);
                    Vector2 glOrigin = new Vector2(500f, 500f);
                    Vector2 gbOrigin = new Vector2(400f, 400f);
                    Vector2 starOrigin = new Vector2(36f, 36f);

                    Main.EntitySpriteDraw(giantLight, sunPos, null, baseYellow * 0.1f * scaleAlpha, 0f, glOrigin, new Vector2(0.5f, 0.5f), SpriteEffects.None, 0f);
                    Main.EntitySpriteDraw(giantLight, sunPos, null, baseYellow * 0.12f * scaleAlpha, 0f, glOrigin, new Vector2(1f, 1f), SpriteEffects.None, 0f);
                    Main.EntitySpriteDraw(greatBlast, Vector2.Lerp(sunPos, center, 0.1f), null, baseYellow * 0.12f * scaleAlpha, 0f, gbOrigin, 0.3f, SpriteEffects.None, 0f);
                    Main.EntitySpriteDraw(greatBlast, Vector2.Lerp(sunPos, center, 0.2f), null, baseYellow * 0.12f * scaleAlpha, 0f, gbOrigin, 0.1f, SpriteEffects.None, 0f);

                    Vector2 innerCenter = Vector2.Lerp(sunPos, center, 0.5f);
                    Color c1 = baseYellow * 0.1f * scaleAlpha;
                    Vector2 s2 = new Vector2(2f, 2f);
                    for (int i = 0; i < _cojInnerStarOffsets.Length; i++)
                    {
                        Main.EntitySpriteDraw(starTex, innerCenter + _cojInnerStarOffsets[i], null, c1, _cojInnerStarAngles[i], starOrigin, s2, SpriteEffects.None, 0f);
                    }

                    float outerRadius = Math.Max(Main.screenWidth, Main.screenHeight) * 0.45f;
                    Color c2 = baseYellow * 0.15f * scaleAlpha;
                    Vector2 sOuter = new Vector2(5f, 10f);
                    for (int j = 0; j < _cojOuterStarDirs.Length; j++)
                    {
                        Main.EntitySpriteDraw(starTex, center + _cojOuterStarDirs[j] * outerRadius, null, c2, _cojOuterStarAngles[j], starOrigin, sOuter, SpriteEffects.None, 0f);
                    }
                });

                ActiveHooksCount++;
            }
            catch { }
        }

        private static void EnsureCojSkiesBound(Assembly cojAsm)
        {
            if (_cojSkiesBound)
                return;

            try
            {
                if (SkyManager.Instance == null)
                    return;

                Func<float> BuildSkyOpacityGetter(string key, string typeName)
                {
                    CustomSky sky = SkyManager.Instance[key];
                    Type t = cojAsm.GetType(typeName);
                    FieldInfo f = t?.GetField("opacity", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (sky == null || t == null || f == null || !t.IsInstanceOfType(sky))
                        return null;
                    return Expression.Lambda<Func<float>>(Expression.Field(Expression.Constant(sky, t), f)).Compile();
                }

                var clearG = BuildSkyOpacityGetter("CojClear", "ContinentOfJourney.Weather.WeatherVisual_Clear_Sky");
                var hotG = BuildSkyOpacityGetter("CojHot", "ContinentOfJourney.Weather.WeatherVisual_Hot_Sky");
                var typG = BuildSkyOpacityGetter("CojTyphoon", "ContinentOfJourney.Weather.WeatherVisual_Typhoon_Sky");
                var nucG = BuildSkyOpacityGetter("CojNuclear", "ContinentOfJourney.Weather.WeatherVisual_Nuclear_Sky");
                if (clearG == null || hotG == null || typG == null || nucG == null)
                    return;

                _getCojClearOpacity = clearG;
                _getCojHotOpacity = hotG;
                _getCojTyphoonOpacity = typG;
                _getCojNuclearOpacity = nucG;
                _cojSkiesBound = true;
            }
            catch { }
        }

        // -------------------- ImproveGame RenderTargetContentSystem Zero-Alloc --------------------
        private static void TryHookImproveGameRenderTargetContentSystem(Assembly improveAsm)
        {
            if (improveAsm == null)
                return;

            const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags AnyInst = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            try
            {
                Type rtSysType = improveAsm.GetType("ImproveGame.Common.RenderTargetContents.RenderTargetContentSystem");
                Type uiCfgType = improveAsm.GetType("ImproveGame.Common.Configs.UIConfigs");
                Type itemSlotType = improveAsm.GetType("ImproveGame.Common.RenderTargetContents.ItemSlotContent");
                Type nestedC = rtSysType?.GetNestedType("<>c", BindingFlags.NonPublic);
                if (rtSysType == null || uiCfgType == null || itemSlotType == null || nestedC == null)
                    return;

                MethodInfo newDrawMi = null;
                foreach (MethodInfo mi in nestedC.GetMethods(AnyInst))
                {
                    ParameterInfo[] ps = mi.GetParameters();
                    if (mi.Name.Contains("<Load>b__", StringComparison.Ordinal) &&
                        ps.Length == 1 &&
                        ps[0].ParameterType == typeof(On_TimeLogger.orig_NewDrawFrame))
                    {
                        newDrawMi = mi;
                        break;
                    }
                }
                if (newDrawMi == null)
                    return;

                PropertyInfo uiInstProp = uiCfgType.GetProperty("Instance", AnyStatic);
                FieldInfo uiThemeField = uiCfgType.GetField("ThemeType", AnyInst);
                FieldInfo itemSlotField = rtSysType.GetField("ItemSlotTarget", AnyStatic);
                FieldInfo stackListField = rtSysType.GetField("StackNumberRenderTargets", AnyStatic);
                FieldInfo slotThemeField = itemSlotType.GetField("Theme", AnyInst);
                PropertyInfo isReadyProp = typeof(ARenderTargetContentByRequest).GetProperty("IsReady", BindingFlags.Public | BindingFlags.Instance);

                if (uiInstProp == null || uiThemeField == null || itemSlotField == null ||
                    stackListField == null || slotThemeField == null || isReadyProp == null)
                {
                    return;
                }

                MemberExpression uiInstExpr = Expression.Property(null, uiInstProp);
                _getImproveUiThemeType = Expression.Lambda<Func<int>>(
                    Expression.Condition(
                        Expression.Equal(uiInstExpr, Expression.Constant(null, uiCfgType)),
                        Expression.Constant(-1),
                        Expression.Convert(Expression.Field(uiInstExpr, uiThemeField), typeof(int)))
                ).Compile();

                MemberExpression slotExpr = Expression.Field(null, itemSlotField);
                _getImproveItemSlotTheme = Expression.Lambda<Func<int>>(
                    Expression.Condition(
                        Expression.Equal(slotExpr, Expression.Constant(null, itemSlotType)),
                        Expression.Constant(-2),
                        Expression.Convert(Expression.Field(slotExpr, slotThemeField), typeof(int)))
                ).Compile();

                _getImproveItemSlotReady = Expression.Lambda<Func<bool>>(
                    Expression.AndAlso(
                        Expression.NotEqual(slotExpr, Expression.Constant(null, itemSlotType)),
                        Expression.Property(Expression.Convert(slotExpr, typeof(ARenderTargetContentByRequest)), isReadyProp))
                ).Compile();

                _getImproveStackTargets = Expression.Lambda<Func<List<ARenderTargetContentByRequest>>>(
                    Expression.Field(null, stackListField)
                ).Compile();

                MonoModHooks.Add(newDrawMi, (OrigImproveRtNewDrawFrame hookOrig, object self, On_TimeLogger.orig_NewDrawFrame orig) =>
                {
                    if (!IsModpackMicroFixEnabled())
                    {
                        hookOrig(self, orig);
                        return;
                    }

                    if (_getImproveUiThemeType() == _getImproveItemSlotTheme() && _getImproveItemSlotReady())
                    {
                        List<ARenderTargetContentByRequest> list = _getImproveStackTargets();
                        bool allReady = true;
                        if (list != null)
                        {
                            for (int i = 0; i < list.Count; i++)
                            {
                                ARenderTargetContentByRequest rt = list[i];
                                if (rt != null && !rt.IsReady)
                                {
                                    allReady = false;
                                    break;
                                }
                            }
                        }

                        if (allReady)
                        {
                            orig();
                            return;
                        }
                    }

                    hookOrig(self, orig);
                });

                ActiveHooksCount++;
            }
            catch { }
        }

        // -------------------- fgpt Reload KeyNotFoundException Guard --------------------
        private static void TryHookFgptInputFix(Assembly fgptAsm)
        {
            if (fgptAsm == null)
                return;

            try
            {
                Type sysType = fgptAsm.GetType("fgpt.UI.ItemPrefixCyclerSystem");
                MethodInfo postUpd = sysType?.GetMethod("PostUpdateInput", BindingFlags.Public | BindingFlags.Instance);
                if (postUpd != null)
                {
                    MonoModHooks.Add(postUpd, (OrigModSystemPostUpdateInput orig, ModSystem self) =>
                    {
                        try
                        {
                            orig(self);
                        }
                        catch (KeyNotFoundException)
                        {
                        }
                        catch (NullReferenceException)
                        {
                        }
                    });
                    ActiveHooksCount++;
                }
            }
            catch { }
        }

        // -------------------- Calamity MultiVariantWall Lookup --------------------
        private static bool[] GetCalMultiVariantWallLookup()
        {
            bool[] existing = _calIsMultiVariantWall;
            int count = WallLoader.WallCount;
            if (existing != null && existing.Length >= count)
                return existing;

            Type mvType = _calMultiVariantWallType;
            if (mvType == null || count <= 0)
                return null;

            var lookup = new bool[count];
            for (int w = 0; w < count; w++)
            {
                ModWall mw = WallLoader.GetWall(w);
                if (mw != null && mvType.IsInstanceOfType(mw))
                    lookup[w] = true;
            }
            _calIsMultiVariantWall = lookup;
            return lookup;
        }

        // -------------------- SOTS Glowing Wall Caching & Low-Fidelity Draw --------------------
        private static void TryHookSotsWallDraws(Assembly sotsAsm)
        {
            if (sotsAsm == null)
                return;

            const BindingFlags AnyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;

            try
            {
                Type sotsType = sotsAsm.GetType("SOTS.SOTS");
                Type sotsCfgType = sotsAsm.GetType("SOTS.SOTSConfig");
                PropertyInfo cfgProp = sotsType?.GetProperty("Config", AnyStatic);
                PropertyInfo lowFidProp = sotsCfgType?.GetProperty("lowFidelityMode", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                FieldInfo lowFidField = sotsCfgType?.GetField("lowFidelityMode", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);

                if (cfgProp != null && (lowFidProp != null || lowFidField != null))
                {
                    MemberExpression cfgExpr = Expression.Property(null, cfgProp);
                    MemberExpression lowFidExpr = lowFidProp != null
                        ? Expression.Property(cfgExpr, lowFidProp)
                        : Expression.Field(cfgExpr, lowFidField);
                    _getSotsLowFidelity = Expression.Lambda<Func<bool>>(
                        Expression.Condition(
                            Expression.Equal(cfgExpr, Expression.Constant(null, sotsCfgType)),
                            Expression.Constant(false),
                            lowFidExpr)
                    ).Compile();
                }

                Type avarType = sotsAsm.GetType("SOTS.Items.Planetarium.Blocks.AvaritianPlatingWallWall");
                MethodInfo avarDraw = avarType?.GetMethod(
                    "DrawWallGlow",
                    AnyStatic,
                    null,
                    new[] { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch) },
                    null);
                if (avarDraw != null)
                {
                    MonoModHooks.Add(avarDraw, HookSotsAvaritianWallGlow);
                    ActiveHooksCount++;
                }

                Type gulaType = sotsAsm.GetType("SOTS.Items.AbandonedVillage.GulaPlatingWallWall");
                MethodInfo gulaDraw = gulaType?.GetMethod(
                    "DrawWallGlow",
                    AnyStatic,
                    null,
                    new[] { typeof(int), typeof(int), typeof(int), typeof(SpriteBatch) },
                    null);
                if (gulaDraw != null)
                {
                    MonoModHooks.Add(gulaDraw, HookSotsGulaWallGlow);
                    ActiveHooksCount++;
                }
            }
            catch { }
        }

        private static void HookSotsAvaritianWallGlow(OrigSotsDrawWallGlow orig, int wallType, int i, int j, SpriteBatch spriteBatch)
        {
            if (!IsModpackMicroFixEnabled())
            {
                orig(wallType, i, j, spriteBatch);
                return;
            }

            _sotsAvaritianWallGlowAsset ??= ModContent.Request<Texture2D>("SOTS/Items/Planetarium/Blocks/AvaritianPlatingWallWallGlow", AssetRequestMode.ImmediateLoad);
            Texture2D glowTex = _sotsAvaritianWallGlowAsset.Value;
            if (glowTex == null || (uint)wallType >= (uint)TextureAssets.Wall.Length)
            {
                orig(wallType, i, j, spriteBatch);
                return;
            }

            Asset<Texture2D> wallAsset = TextureAssets.Wall[wallType];
            if (!wallAsset.IsLoaded)
                Main.instance.LoadWall(wallType);

            DrawSotsWallGlowFast(wallAsset.Value, glowTex, i, j, spriteBatch, isGula: false);
        }

        private static void HookSotsGulaWallGlow(OrigSotsDrawWallGlow orig, int wallType, int i, int j, SpriteBatch spriteBatch)
        {
            if (!IsModpackMicroFixEnabled())
            {
                orig(wallType, i, j, spriteBatch);
                return;
            }

            _sotsGulaWallGlowAsset ??= ModContent.Request<Texture2D>("SOTS/Items/AbandonedVillage/GulaPlatingWallWallGlow", AssetRequestMode.ImmediateLoad);
            Texture2D glowTex = _sotsGulaWallGlowAsset.Value;
            if (glowTex == null || (uint)wallType >= (uint)TextureAssets.Wall.Length)
            {
                orig(wallType, i, j, spriteBatch);
                return;
            }

            Asset<Texture2D> wallAsset = TextureAssets.Wall[wallType];
            if (!wallAsset.IsLoaded)
                Main.instance.LoadWall(wallType);

            DrawSotsWallGlowFast(wallAsset.Value, glowTex, i, j, spriteBatch, isGula: true);
        }

        private static void DrawSotsWallGlowFast(Texture2D baseTex, Texture2D glowTex, int i, int j, SpriteBatch spriteBatch, bool isGula)
        {
            Tile tile = Main.tile[i, j];
            Rectangle frame = new Rectangle(tile.WallFrameX, tile.WallFrameY, 32, 32);
            Color color = WorldGen.paintColor(tile.WallColor) * (100f / 255f);
            color.A = 0;

            float uniquenessCounter = Main.GlobalTimeWrappedHourly * -100f + (i + j) * 5f;
            float alphaMult = 0.55f + 0.45f * MathF.Sin(MathHelper.ToRadians(uniquenessCounter));
            float off = Main.drawToScreen ? 0f : Main.offScreenRange;
            Vector2 drawPos = new Vector2(i * 16 - (int)Main.screenPosition.X + off - 8f, j * 16 - (int)Main.screenPosition.Y + off - 8f);

            spriteBatch.Draw(baseTex, drawPos, frame, Lighting.GetColor(i, j, Color.White), 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);

            if (_getSotsLowFidelity != null && _getSotsLowFidelity())
            {
                float mult = isGula ? 1.6f : 0.9f;
                spriteBatch.Draw(glowTex, drawPos, frame, color * (alphaMult * mult), 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
                return;
            }

            int passes = isGula ? 2 : 3;
            float passMult = isGula ? 1.15f : 0.4f;
            Color glowCol = color * (alphaMult * passMult);
            for (int k = 0; k < passes; k++)
            {
                Vector2 jitter = k == 0
                    ? Vector2.Zero
                    : new Vector2(Main.rand.NextFloat(-1f, 1f) * (0.2f * k), Main.rand.NextFloat(-1f, 1f) * (0.2f * k));
                spriteBatch.Draw(glowTex, drawPos + jitter, frame, glowCol, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
            }
        }
    }

    /// <summary>
    /// Attaches strictly to specific rare projectiles (Wrap_proj, DarkSludge, StellarBlackHole,
    /// IntergelacticMinionOrbitingRocks, NebulaSpear, NovaBeam, Infernum pulse/cull/specialized)
    /// so per-frame full-array scans can skip in O(1).
    /// </summary>
    public class ModpackProjectilePresenceTracker : GlobalProjectile
    {
        private static int ComputeProjTrackMask(int type)
        {
            int mask = 0;
            if (type == ModpackCompatHooksSystem.WrapProjType) mask |= ModpackCompatHooksSystem.TrackWrapProj;
            if (type == ModpackCompatHooksSystem.DarkSludgeType) mask |= ModpackCompatHooksSystem.TrackDarkSludge;
            if (type == ModpackCompatHooksSystem.StellarBlackHoleType) mask |= ModpackCompatHooksSystem.TrackStellarBlackHole;
            if (type == ModpackCompatHooksSystem.CatalystRocksType) mask |= ModpackCompatHooksSystem.TrackCatalystRocks;
            if (type == ModpackCompatHooksSystem.CatalystNebulaSpearType ||
                type == ModpackCompatHooksSystem.CatalystNovaBeamType)
                mask |= ModpackCompatHooksSystem.TrackCatalystNebulaBeam;
            if (type == ModpackCompatHooksSystem.ViridVanguardBladeType)
                mask |= ModpackCompatHooksSystem.TrackViridVanguard;
            if (type == ModpackCompatHooksSystem.RagnarokScourgesWormType)
                mask |= ModpackCompatHooksSystem.TrackRagnarokWorm;

            int[] catFlames = ModpackCompatHooksSystem.CatalystPostDrawFlamethrowerTypes;
            for (int i = 0; i < catFlames.Length; i++)
            {
                if (type == catFlames[i])
                {
                    mask |= ModpackCompatHooksSystem.TrackCatalystPostDrawPlr;
                    break;
                }
            }

            if (ModpackCompatHooksSystem.InfernumPulseRingType != null ||
                ModpackCompatHooksSystem.InfernumCullDrawerType != null ||
                ModpackCompatHooksSystem.InfernumSpecializedType != null ||
                ModpackCompatHooksSystem.InfernumAboveWaterType != null)
            {
                ModProjectile mp = ProjectileLoader.GetProjectile(type);
                if (mp != null)
                {
                    Type mpType = mp.GetType();
                    if (ModpackCompatHooksSystem.InfernumPulseRingType != null &&
                        ModpackCompatHooksSystem.InfernumPulseRingType.IsAssignableFrom(mpType))
                        mask |= ModpackCompatHooksSystem.TrackInfernumPulseRing;

                    if (ModpackCompatHooksSystem.InfernumCullDrawerType != null &&
                        ModpackCompatHooksSystem.InfernumCullDrawerType.IsAssignableFrom(mpType))
                        mask |= ModpackCompatHooksSystem.TrackInfernumCull;

                    if (ModpackCompatHooksSystem.InfernumSpecializedType != null &&
                        ModpackCompatHooksSystem.InfernumSpecializedType.IsAssignableFrom(mpType))
                        mask |= ModpackCompatHooksSystem.TrackInfernumSpecialized;

                    if (ModpackCompatHooksSystem.InfernumAboveWaterType != null &&
                        ModpackCompatHooksSystem.InfernumAboveWaterType.IsAssignableFrom(mpType))
                        mask |= ModpackCompatHooksSystem.TrackInfernumAboveWater;
                }
            }

            return mask;
        }

        private static void EnsureProjMaskCacheCapacity(int type)
        {
            int[] cache = ModpackCompatHooksSystem._projTrackMaskCache;
            int required = Math.Max(type + 32, ProjectileLoader.ProjectileCount + 32);
            if (cache != null && cache.Length >= required)
                return;

            int oldLen = cache?.Length ?? 0;
            Array.Resize(ref cache, required);
            for (int i = oldLen; i < cache.Length; i++)
                cache[i] = -1;
            ModpackCompatHooksSystem._projTrackMaskCache = cache;
        }

        private static int Classify(int type)
        {
            if (type <= 0)
                return 0;

            int[] cache = ModpackCompatHooksSystem._projTrackMaskCache;
            if (cache != null && (uint)type < (uint)cache.Length)
            {
                int cached = cache[type];
                if (cached >= 0)
                    return cached;
            }

            int mask = ComputeProjTrackMask(type);
            EnsureProjMaskCacheCapacity(type);
            ModpackCompatHooksSystem._projTrackMaskCache[type] = mask;
            return mask;
        }

        public override bool AppliesToEntity(Projectile entity, bool lateInstantiation)
        {
            return Classify(entity.type) != 0;
        }

        public override void OnSpawn(Projectile projectile, IEntitySource source)
        {
            ModpackCompatHooksSystem._projSeenThisTickMask |= Classify(projectile.type);
        }

        public override void PostAI(Projectile projectile)
        {
            ModpackCompatHooksSystem._projSeenThisTickMask |= Classify(projectile.type);
        }
    }
}
