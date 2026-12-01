# VI All-in-one Launcher → LauncherV 功能适配方案

日期：2026-12-01
来源项目（只读，不改动）：`D:\DEEPSEEK\GTA6\launcher\dist\VI All-in-one Launcher`
目标项目：`D:\DEEPSEEK\GTA6\New\LauncherV`

---

## 1. 两个项目的现状

### 1.1 来源项目：VI All-in-one Launcher（Electron 33）

| 项目 | 内容 |
| --- | --- |
| 技术栈 | Electron 33 + 原生 HTML/CSS/JS（无框架、无构建步骤） |
| 打包形态 | `VI All-in-one Launcher.exe`（188 MB）+ `resources/app`（asar 解包目录） |
| 主进程入口 | `src/main/main.js`（2124 行，单文件装配所有 IPC） |
| 桥接层 | `src/preload/preload.js`（contextBridge 暴露 `window.launcher`，约 40 个命名空间方法） |
| 渲染层入口 | `src/renderer/index.html` → `app.js`（3362 行）+ `styles.css`（3348 行） |
| 资源 | `resources/adapters.json`（65 个仓库清单，160 KB）、`resources/build-recipes.json`（13 份编译配方，24 KB）、`resources/seed/dashboard.json`（600 KB 云档案快照）、`resources/seed/icons/`（117 个仓库图标，2 MB） |
| 数据目录 | `%LOCALAPPDATA%\LauncherVI`（`store.js` 单文件 JSON，schema 6） |

主进程模块划分（`src/main/`）：

- `main.js`：窗口、托盘、缩放、全部 `ipcMain.handle` 注册（约 60 个通道）。
- `store.js`：设置 + 已部署登记（原子写 JSON）。
- `adapters.js` / `catalog.js`：内置适配清单 + 远程覆盖；GitHub Release 目录。
- `deploy.js`：`解析 Release → 选资产 → 下载 → 解压 → 定位 exe → 登记`。
- `lib/net.js`：零依赖 HTTPS 客户端（重定向、gzip/br、ETag 磁盘缓存、代理 CONNECT 隧道、GitHub API）。
- `lib/job.js`：任务总线（进度 / 日志 / 取消 / 子进程树 kill）。
- `lib/fsx.js`：下载、zip/7z/tar.gz 解压、目录大小、删除。
- `lib/scan.js`：`game_scarlett_master.exe` / `victory.toml` 扫描。
- `engine/launch.js`：参数模板展开（`{placeholders}` + `when` 守卫）、环境变量、启动、崩溃码解释、Series S 重试。
- `engine/headless.js`：静默入口探测（GUI 子系统跳过、`--help` 试探）。
- `engine/profile.js`：读端口 `--help`/脚本推导启动参数与缓存键（1247 行）。
- `engine/precompile.js`：着色器预编译参数与缓存目录。
- `engine/saves.js`：存档布局解析（`SARC*~<16hex>/v<N>/{0,1,manifest}`）、导入/备份/还原。
- `engine/build.js`：Rust/MSVC/SDK/Git 工具链探测、git/zip 取源码、cargo 构建、产物收集。
- `engine/clones.js`：仅发布壳程序的仓库的源码检出管理。
- `engine/updates.js`：版本解析（`v2026.11.29.01`/`build-768`/`0.5.8`）与更新判定。
- `theme.js` / `wallpaper.js` / `wallpaper-engine.js` / `media.js` / `scene-store.js` / `icons.js` / `news.js`：壁纸取色、Wallpaper Engine 库读取、自定义协议、图标缓存、工程动态。

### 1.2 目标项目：LauncherV（WinUI 3）

| 项目 | 内容 |
| --- | --- |
| 技术栈 | C# / .NET 8 / WinUI 3（Windows App SDK 1.8），x64，自包含发布 |
| 入口 | `App.xaml.cs`（`OnLaunched` → `MainWindow`）→ `MainWindow.xaml.cs` |
| 主界面 | `MainWindow.xaml`（282 行）：标题栏、欢迎语/账号区、仓库下拉、启动按钮、设置面板 `SettingsPane`、左侧快捷栏、主题播放层 |
| 设置面板 | `SettingsPane.xaml`（659 行）：8 个栏目（通用/账号/连接/仓库/存档/个性化/更新/关于），`UpdateCategoryContent()` 按 `_categories[]` 索引切页 |
| 仓库/存档页 | `LauncherRepositoryPane.xaml(.cs)`：**纯内存演示**，`RepositoryNames` 为硬编码 6 个名字，进度用 120 ms 定时器模拟 |
| 通用页 | `SettingsPane.GameLocationsPreview.cs`：游戏程序/仓库目录/着色器缓存**三张预览卡，不读写磁盘** |
| 配置 | `launcher-defaults.json`（内嵌）：仓库列表（rockstar/steam/epic）、问候语、背景 |
| 文案 | `launcher-strings.json`（内嵌，4 语言，282 键） |
| 数据目录 | `%LOCALAPPDATA%\Ramirinko\LauncherVI\`（`appearance.json`、`connection.json`、`dashboard-cards.json`） |
| 已有能力 | 账号授权（PKCE）、连接/代理设置、主题包、动态壁纸播放层、签名更新客户端、信息窗宿主、协议链接 |

结论：目标项目**界面骨架与本地化体系已完备**，缺的是来源项目的全部业务引擎；仓库页、存档页、游戏路径页目前是演示态。

---

## 2. 适配原则

1. **不动来源项目**：只读取其源码与资源，作为行为规格与数据来源。
2. **功能区域不变**：首页（仓库选择 + 启动 + 更多）、仓库页、存档页、设置页保持现有版式与导航方式；缺失能力以新增设置栏目承载。
3. **逻辑用 C# 重写**：不嵌入 Node/Electron，不引入 Node 运行时；所有引擎改写为可单测的静态类 + 任务对象。
4. **沿用目标项目已有的安全基线**：
   - 网络只走 `LauncherConnectionHttp` 的直连/代理策略，匿名代理不转发系统凭据；
   - 远程清单只提供**元数据**（仓库、版本、URL、参数模板），不提供可执行命令；
   - 所有写入限制在数据目录 / 用户显式选择的部署根目录内，拒绝路径穿越与重解析点逃逸；
   - 下载与解压有字节上限、条目数上限，先落 staging 再切换。
5. **演示态替换为真实实现**：`LauncherRepositoryPane` 的内存进度改为真实任务进度；游戏路径页的预览卡改为真实读写。

---

## 3. 功能映射表

| 来源功能 | 目标实现（新增文件） | 界面落点 |
| --- | --- | --- |
| 设置存储 / 已部署登记 | `Engine/LauncherSettings.cs` | — |
| 数据目录、slug、端口目录 | `Engine/LauncherPaths.cs` | — |
| 任务（进度/日志/取消） | `Engine/LauncherJob.cs` | 首页任务条、仓库行进度 |
| 日志 | `Engine/LauncherLog.cs` | 关于页“打开日志” |
| HTTP（代理/重定向/缓存/ETag） | `Engine/LauncherNet.cs` | — |
| 适配清单（内置 + 远程覆盖） | `Engine/LauncherAdapters.cs` | 仓库页、仓库下拉 |
| 云档案 + 图标 + 工程动态 | `Engine/LauncherDashboard.cs`、`Engine/LauncherIcons.cs`、`Engine/LauncherNews.cs` | 首页动态时间线、仓库图标 |
| Release 目录 | `Engine/LauncherCatalog.cs` | 仓库页“检查更新/版本” |
| 一键部署（下载→解压→找 exe→登记） | `Engine/LauncherDeploy.cs`、`Engine/LauncherArchive.cs`、`Engine/LauncherExe.cs` | 仓库页“部署/重新部署/启动” |
| 更新检测与静默更新 | `Engine/LauncherUpdates.cs` | 标题栏更新 chip、云控页“可用更新” |
| 启动参数模板 + 守卫 | `Engine/LauncherLaunch.cs` | 启动参数页、首页“快速参数” |
| 静默启动探测 | `Engine/LauncherHeadless.cs` | 启动参数页“启动方式” |
| 参数探测（help 解析） | `Engine/LauncherProfile.cs` | 启动参数页“重新探测” |
| 预编译与缓存 | `Engine/LauncherPrecompile.cs` | 预编译与缓存页 |
| 存档管理 | `Engine/LauncherSaves.cs` | 存档页 |
| 游戏目录扫描 | `Engine/LauncherScan.cs` | 游戏目录页 |
| 源码编译 | `Engine/LauncherBuild.cs`（配方内嵌） | 源码编译页 |
| 源码检出 | `Engine/LauncherClones.cs` | 源码编译页 |
| Wallpaper Engine 壁纸 | `Engine/LauncherWallpaperEngine.cs` | 个性化页 |
| 壁纸取色主题 | 复用 `MainWindow.Themes` / 新增取色 | 个性化页 |
| 自定义壁纸 | `Engine/LauncherWallpaper.cs` | 个性化页 |

不迁移项（Electron 平台专属，目标已有等价实现）：无边框自绘标题栏与窗口按钮、托盘、`webContents` 缩放、`we-media://` 自定义协议（改用 `BitmapImage`/`MediaPlayerElement`）。

---

## 4. 设置栏目调整

保留现有 8 栏不变，**新增 5 栏**，按来源项目的四组语义插入：

| 位置 | 栏目 | Tag | 内容 |
| --- | --- | --- | --- |
| 仓库之后 | 游戏目录 | `gameDirectory` | 游戏目录、主程序、扫描/自动查找/打开；部署根目录；每个已部署仓库一行（图标/版本/大小/路径/打开/移除） |
| 游戏目录之后 | 启动参数 | `launchParams` | 分辨率档、DLSS、帧生成、帧率上限、Series S、`--set` 键值、附加参数、启动方式、命令预览 |
| 存档之后 | 预编译与缓存 | `precompile` | 启动前预编译、缓存位置/目录/线程数/范围、立即预编译、清空缓存 |
| 更新之后 | 源码编译 | `sourceBuild` | 工具链四项检测 + winget 安装、构建选项、编译记录、可编译仓库列表 |
| 源码编译之后 | 云控与适配源 | `cloudSources` | 可用更新（立即检查/全部更新/逐条）、云档案地址与刷新、适配清单地址与载入、代理与 Token 提示 |

个性化页追加：Wallpaper Engine 库选择、自定义壁纸、压暗/模糊/毛玻璃（复用现有材质与缩放控件）。

---

## 5. 数据与存储

数据目录：`%LOCALAPPDATA%\Ramirinko\LauncherVI\`（可用 `LAUNCHER_VI_DATA` 覆盖，便于隔离测试）

```
settings.json        设置 + installed 登记 + stats（原子写，schema 1）
logs/launcher.log    滚动日志
cache/dashboard.json 云档案（ETag 条件请求）
cache/adapters.remote.json
cache/icons/<slug>.<ext>
ports/<owner_repo>/  默认部署根目录
save-backups/
wallpapers/
```

内嵌资源（`EmbeddedResource`）：`adapters.json`、`build-recipes.json`、`seed/dashboard.json`；图标目录随输出复制。

---

## 6. 实施阶段

| 阶段 | 内容 | 验证 |
| --- | --- | --- |
| 1 | 路径/设置/任务/日志/网络/压缩/PE 基础层 | `dotnet build`，离线单测式自检 |
| 2 | 适配清单、云档案、图标、动态 | 内置清单 65 条可枚举；seed 档案可读 |
| 3 | 部署/更新/启动/预编译/存档/扫描 | 用本地 zip 走通部署到临时目录 |
| 4 | 参数探测、静默启动、源码编译、克隆 | 工具链探测输出四项状态 |
| 5 | Wallpaper Engine + 取色 | 本机无 WE 时优雅降级 |
| 6 | UI 适配与新增栏目 | 逐页打开无异常，导航/键盘可用 |
| 7 | 文案四语言、编译、回归 | `dotnet build` 0 错误；手动冒烟 |

---

## 7. 风险与取舍

- **来源项目的端口可执行文件为未签名第三方构建**：部署页沿用来源的“不下载游戏本体、只下载 Release 产物”定位，并在界面保留风险提示。
- **源码编译依赖 Rust/MSVC/SDK/Git**：探测缺失时只给 winget 安装入口，不自动静默安装。
- **存档布局为逆向结论**：只做目录级复制/备份，不解析存档载荷；解析失败时降级为“未知槽位”。
- **图标与云档案体积**：seed 档案 600 KB、图标 2 MB 随包分发，首次启动即离线可用。
