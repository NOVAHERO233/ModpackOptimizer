# Modpack Performance Optimizer

面向 **tModLoader 1.4.4** 高负载大型多人/单人整合包（如 Calamity、Infernum、Thorium、SOTS、ContinentOfJourney、Ragnarok、ImproveGame、SilkyUIFramework 等数十个 Mod 共存环境）的深度性能优化模组。

- **Mod 名称**：Modpack Performance Optimizer
- **作者**：`NOVAHERO233`
- **版本**：`1.0.0`
- **适用端**：双端（Client & Server，客户端优化与服务端网络同步优化各自生效）

---

## 直接安装使用

仓库根目录已附带编译好的 [`ModpackOptimizer.tmod`](./ModpackOptimizer.tmod)：

1. 下载 `ModpackOptimizer.tmod`。
2. 放入以下任意目录：
   - 全局 Mods 目录：`Documents\My Games\Terraria\tModLoader\Mods\`
   - 或整合包独立 Mods 目录：`Documents\My Games\Terraria\tModLoader\Mods\ModPacks\<整合包名>\Mods\`
3. 在游戏模组列表启用 **Modpack Performance Optimizer**（服务端/联机建议房主与客户端同时启用以获得完整网络同步与实体裁剪收益）。

---

## 核心优化模块

| 模块 | 作用说明 |
|---|---|
| `Systems/ParallelEngineSystem.cs` | 持久化零分配工作窃取线程池，替代 `FastParallel.For` / `HighFPSSupport` 光扫描每次调用的闭包与任务分配；多线程加速 `LightMap.BlurPass` 与 `LightingEngine.ExportToMiniMap`。 |
| `Systems/MultiCoreRenderSystem.cs` | 相机在 `offScreenRange` 安全范围内且地形未变更时节流 `RenderTiles`/`RenderWalls`/`RenderBackground`/`RenderWater` RenderTarget 重绘；跳过同 tick 插值帧上的重复工作；零分配复用 `DrawInterface` 与玩家筛选列表。 |
| `Systems/ChatTextOptimizerSystem.cs` | 消除原版 `ChatManager` 中的未编译 `Regex.Split` 与冗余字符串切分，缓存 `GetStringSize`、`MeasureString`、纯文本 `TextSnippet[]`，为单行带阴影文字提供 0 分配快速绘制路径。 |
| `Systems/AssetPathCacheSystem.cs` | 缓存 `ModContent.SplitName` 与 `ReLogic.Content.AssetPathHelper.CleanPath`，消除各 Mod 高频调用 `ModContent.Request<T>` 引起的字符串分配峰值。 |
| `Systems/OptimizerHooksSystem.cs` | 屏幕外粒子/光照裁剪与软上限平滑收敛（Dust / Light / Gore / CombatText）、配方查找节流、Smart GC 调优与主线程调度优化。 |
| `Systems/MultiplayerNetSystem.cs` | 服务端同 tick 重复 `SyncNPC` / `SyncProjectile` / `TileSquare` 广播去重、活跃客户端索引缓存，减轻联机主线程与网络拥塞。 |
| `Systems/ModpackCompatHooksSystem.cs` | 针对大型 Mod 的无损运行时快速通道（Calamity 粒子/熔岩 RT/像素化/多变体墙 O(1) 过滤/玩家绘制缓存、Infernum 屏幕覆盖与天界光、Catalyst/Ragnarok 空渲染跳过、ImproveGame 背包统计零分配、SilkyUI/ImproveGame 毛玻璃 20Hz 节流、SOTS 发光墙体纹理缓存与低画质通道、ContinentOfJourney 晴天叠加缓存等）。 |
| `Systems/OptimizerHUDSystem.cs` | 按需开关的轻量级性能监控 HUD（4Hz 零分配刷新）。 |
| `Systems/FrameProfilerSystem.cs` | 低开销阶段计时与 `Alloc`/GC 采样探针（支持日志输出与可选的逐 Mod 细粒度排查开关）。 |

---

## 主要配置项

- **客户端配置**（`OptimizerConfig.cs`）：粒子与光照裁剪、粒子/飘字软上限、持久化并行池与工作窃取、RenderTarget 节流与插值帧缓存、零分配引擎钩子、文本渲染优化、Modpack 专属兼容优化、HUD 与日志采样开关（含可选重载开启的逐 Mod 深度剖析开关 `EnableDeepPerModProfiling`）。
- **服务端配置**（`ServerOptimizerConfig.cs`）：联机同步包去重与节流开关。

---

## 从源码构建

1. 安装 **.NET 8 SDK** 与 **Terraria + tModLoader 1.4.4**。
2. 在本目录直接调用 tModLoader 构建：
   ```powershell
   & "D:\SteamLibrary\steamapps\common\tModLoader\dotnet\dotnet.exe" "D:\SteamLibrary\steamapps\common\tModLoader\tModLoader.dll" -build "D:\mod 开发\ModpackOptimizer"
   ```
   （如你的 Steam / tModLoader 不在该盘符，替换为实际 `tModLoader` 安装路径即可。）
