# Jalium.UI 手动配置构建说明

本文档面向"**不修改仓库源码**，只在用户本机做配置"的场景。

结论先说：

- 通过本机配置，可以让仓库的 `restore` 正常通过。
- 通过本机配置，可以让底层 managed 项目里的 `Jalium.UI.Input` 和 `Jalium.UI.Media` 编译通过。
- **仅靠本机配置，不能保证整个仓库直接编译通过。**
- 在当前未改源码的状态下，`Jalium.UI.Interop`、`Jalium.UI.Controls`、`Jalium.UI.Xaml`、测试项目以及整套 native 方案，仍可能失败。

## 1. 前置环境

请先在目标电脑安装：

- `.NET SDK 10.0.200` 或兼容的 `net10.0-windows` SDK
- Visual Studio 的 `Desktop development with C++`

说明：

- 如果只编 managed 子项目，`dotnet build` 可以使用。
- 如果要编整套解决方案，仍建议使用 Visual Studio 或 Developer Command Prompt 下的 `MSBuild`，因为仓库包含 native/C++ 工程。

## 2. 先补本地包源目录

仓库里的 `nuget.config` 指向了相对路径 `./packages` 作为本地源。

第一次拉仓库后，请在仓库根目录手动创建：

```powershell
mkdir packages\build
```

这一步的目的不是放包，而是避免 `NU1301`：

```text
本地源"...\packages"不存在
```

## 3. 先做还原

在仓库根目录执行：

```powershell
dotnet restore .\Jalium.UI.slnx -v minimal -p:GenerateAssemblyInfo=true
```

## 4. 重要说明：不要把自定义 obj/bin 放在仓库目录里

下面这些参数：

- `BaseIntermediateOutputPath`
- `IntermediateOutputPath`
- `OutputPath`

不要指到仓库内部的 `src\managed\...\obj_local_*` 或 `bin_local_*`。

原因：

- 仓库默认只排除了 `obj` 和 `bin`
- 没有排除 `obj_local_*`
- 如果你把自定义中间目录放在项目目录下面，第二次编译别的项目时，SDK 可能会把上一次生成的 `AssemblyInfo.cs` 一起扫进去
- 然后就会出现你刚碰到的 `CS0579` 重复特性错误

所以正确做法是：

- 把临时输出放到仓库外，比如 `%TEMP%` 或 `C:\temp`

如果你已经按旧写法跑过一次，请先清掉这些目录：

```powershell
Get-ChildItem .\src\managed -Recurse -Directory | Where-Object Name -like 'obj_local_*' | Remove-Item -Recurse -Force
Get-ChildItem .\src\managed -Recurse -Directory | Where-Object Name -like 'bin_local_*' | Remove-Item -Recurse -Force
```

## 5. 推荐构建顺序

先准备一个仓库外的临时目录：

```powershell
$work = Join-Path $env:TEMP "jalium-manual-build"
New-Item -ItemType Directory -Force `
  -Path "$work\\input\\obj", "$work\\input\\bin", `
        "$work\\media\\obj", "$work\\media\\bin", `
        "$work\\interop\\obj", "$work\\interop\\bin" | Out-Null
```

### 5.1 编译 Jalium.UI.Input

```powershell
dotnet build .\src\managed\Jalium.UI.Input\Jalium.UI.Input.csproj `
  -v minimal `
  -p:GenerateAssemblyInfo=true `
  -p:ProduceReferenceAssembly=false `
  -p:BaseIntermediateOutputPath="$work\input\obj\" `
  -p:IntermediateOutputPath="$work\input\obj\Debug\net10.0-windows\" `
  -p:OutputPath="$work\input\bin\Debug\net10.0-windows\"
```

### 5.2 编译 Jalium.UI.Media

```powershell
dotnet build .\src\managed\Jalium.UI.Media\Jalium.UI.Media.csproj `
  -v minimal `
  -p:GenerateAssemblyInfo=true `
  -p:ProduceReferenceAssembly=false `
  -p:BaseIntermediateOutputPath="$work\media\obj\" `
  -p:IntermediateOutputPath="$work\media\obj\Debug\net10.0-windows\" `
  -p:OutputPath="$work\media\bin\Debug\net10.0-windows\"
```

### 5.3 编译 Jalium.UI.Interop

```powershell
dotnet build .\src\managed\Jalium.UI.Interop\Jalium.UI.Interop.csproj `
  -v minimal `
  -p:GenerateAssemblyInfo=true `
  -p:ProduceReferenceAssembly=false `
  -p:BaseIntermediateOutputPath="$work\interop\obj\" `
  -p:IntermediateOutputPath="$work\interop\obj\Debug\net10.0-windows\" `
  -p:OutputPath="$work\interop\bin\Debug\net10.0-windows\"
```

### 5.4 编译 Jalium.UI.Controls

```powershell
dotnet build .\src\managed\Jalium.UI.Controls\Jalium.UI.Controls.csproj `
  -v minimal `
  -p:GenerateAssemblyInfo=true
```

### 5.5 编译 Jalium.UI.Xaml

```powershell
dotnet build .\src\managed\Jalium.UI.Xaml\Jalium.UI.Xaml.csproj `
  -v minimal `
  -p:GenerateAssemblyInfo=true
```

参数说明：

- `GenerateAssemblyInfo=true`
  让项目文件里的程序集元数据重新生成。
- `ProduceReferenceAssembly=false`
  避免引用程序集路径带来的内部 API 可见性问题。
- `BaseIntermediateOutputPath` / `IntermediateOutputPath` / `OutputPath`
  把本次构建输出放到独立目录里，尽量绕开已有 `obj/bin` 和编译器文件锁。

## 6. Native/C++

### 6.1 前置条件

- Visual Studio C++ 工具链
- Windows SDK
- Vulkan SDK（Vulkan 后端必需）
- Android NDK（Android 构建必需）

### 6.2 Windows 构建

请在 **VS Developer Command Prompt** 或等效的 MSVC 环境中执行：

```powershell
msbuild .\src\native\Jalium.Native.sln /m /p:Configuration=Debug /p:Platform=x64 /v:minimal
```

该解决方案默认通过 CMake 的 `jalium.native.package.complete` 聚合目标生成共享库，
输出到 `src/native/bin/native/win-x64/<Config>` 并写入完整载荷戳。Gallery 在下次
生成或 F5 时会自动复制最新 DLL。若只生成某个手写 shared `vcxproj`，构建会先
撤销旧的完整载荷戳，使项目引用在开发期间改用本次生成的 legacy DLL。

### 6.3 Android 构建

仓库的 .NET 10.0.300 构建使用 workload 集合 `10.0.302.1`，对应 .NET for Android `36.1.69`。发布应用前用 `dotnet workload list` 确认 Android 版本。使用 `36.1.53` 时，反复重建 Activity 会留下 JNI 全局引用。请使用包含[上游修复](https://github.com/dotnet/android/pull/11112)的工具链重新构建应用，运行时随 APK 一起打包。使用更新且已修复的 Android workload 时可跳过以下安装命令。

```bash
dotnet workload install android --version 10.0.302.1

# 使用主机对应的 NDK 工具构建原生库
bash src/native/build-android.sh        # 构建所有 ABI
bash src/native/build-android.sh arm64-v8a  # 仅 arm64
bash src/native/build-android.sh x86_64     # 仅 x86_64

# 通过 adb 验证消息循环、Vulkan 帧调度、软件绘制和三种动态库加载顺序
bash src/native/test-android.sh emulator-5554  # 替换为 adb devices 中的设备序列号
```

CMake 构建目录为 `src/native/out/android/<NDK 版本>/<ABI>/`。Android 项目默认引用 `src/native/out/android-package/`，可通过 `JaliumAndroidNativeRoot` 指定其他完整载荷。单 ABI 构建会使完整性标记失效，构建应用或打包前请运行 `bash src/native/build-android.sh all`。

请成套更新同一次构建的原生库。Android 上跨库使用的画刷等类型由核心库统一提供运行时类型信息。混用旧核心库与新渲染库可能在加载或绘制时失败。构建脚本会拒绝带有 `DF_1_GLOBAL` 的库，避免在 Android 8.1 加载时触发已复现的原生崩溃。设备测试分别让软件后端、Vulkan 后端和核心库先加载，每种顺序都在独立进程中核对两种后端。

原生设备测试会检查旋转后的 Surface 尺寸、Vulkan 重绑和首次使用的特效、交错绘制顺序、字形图集的驻留内存和清理，以及软件后端的圆角采样、渐变色阶和边界、局部刷新与像素格式。在没有 Vulkan 支持的设备上，请另用支持 Vulkan 的设备验证两种后端。

部分 Android 11 模拟器的 Vulkan 驱动曾在 `vkMapMemory` 返回成功时给出未映射的地址。Android 后端在使用映射前检查地址范围。若创建渲染目标时检查失败，自动选择后端的窗口可继续尝试软件绘制。原生测试只有在独立确认驱动映射异常后才会输出 `SKIP Android Vulkan surface lifetime (unmapped driver memory)`。遇到这条记录时，请在该设备上确认应用能显示并响应操作，另用映射正常的设备核对 Vulkan 首帧和表面重建。

如果测试设备已向原生测试进程提供 [Khronos Vulkan 校验层](https://developer.android.com/ndk/guides/graphics/validation-layer)，可运行 `JALIUM_ENABLE_GPU_VALIDATION=1 bash src/native/test-android.sh emulator-5554` 额外检查句柄和描述符的使用。脚本不会安装校验层。指定校验但无法启用或收到错误回调时，测试会失败。

Android 销毁 Surface 时，窗口会先停止渲染并释放对原生窗口的引用。Vulkan 后端在设备空闲后清理交换链、画布、上传缓冲和临时图像。支持重绑的窗口最多保留一套设备与绘制管线，不需要定时唤醒后台应用。

系统发出 [`TRIM_MEMORY_BACKGROUND`](https://developer.android.com/reference/android/content/ComponentCallbacks2#TRIM_MEMORY_BACKGROUND) 表示进程已进入后台缓存列表。此时宿主会清理文字测量缓存。只有在设备未标记为低内存机型、系统未报告低内存且可用内存高于系统阈值时，才允许继续保留已分离的设备。读不到内存状态、收到更强的回收通知或关闭窗口时会释放它。再次进入应用可能需要重新创建管线，首帧可能比普通切回慢。

Android 在进程内最多缓存 24 MiB 已合成的缩略图像素，同时最多排队或处理两张原图。低内存回调和应用退出会清空缩略图缓存，并丢弃尚未完成的旧任务结果。每个绘制上下文另有独立的原生位图缓存，默认预算为 24 MiB，可以用 `RenderContext.BitmapCacheByteBudget` 调整。当帧仍在使用的位图会保留。估算图片页面的峰值内存时，还要计入原图、合成中的临时数据和应用自己保存的图片。

Gallery 在系统标记为低内存的设备、或系统报告总内存不超过 2 GiB 的设备上，将原生位图缓存预算设为 4 MiB。其余设备和无法获得内存信息时仍使用 10 MiB。这个预算只针对单个绘制上下文中的原生位图，不能作为进程内存上限。软件后端另为缩放图和渐变图共享 48 MiB 的缓存。缓存满时，本次刚算完的图仍可用于当前绘制，绘制结束后释放。Android 软件后端对完整缩放后达到 128 KiB 的普通位图，在插入新的缩放结果时只保留最近两份采样，减少滚动产生的不同亚像素位置占用的内存。小图和离屏图层仍沿用各自的缓存策略。

测试恢复速度时，分别检查短时切换、后台停留至少 10 秒、内存压力后的第一帧。Android 的 Activity 启动耗时可能短于 SurfaceView 首帧呈现耗时，需同时观察实际画面。原生测试会在多次重绑后读取像素，检查位图、文字、模糊、转场和玻璃效果。

Android 的 Vulkan 后端会复用横向和纵向模糊的结果来绘制液态玻璃。构建时优先使用 NDK 自带的 `shader-tools` 里的 `glslc` 编译移动端着色器，缺少该工具时使用内嵌版本。设备测试会在同一帧绘制两块玻璃，交换底色后检查边缘过渡和取样坐标。排查局部截屏或高分辨率设备上的异常时，请记录使用的 NDK 版本和 `CMakeCache.txt` 中的 `JALIUM_NDK_GLSLC`。

Android 只对只读挂载上的系统字体使用文件映射，其他字体保留独立的字节快照。原生测试会截断临时字体副本，检查已加载字形仍可用。设备安装了包含“中”字的轮廓字体时，还会并发读取同一字体并对比轮廓。没有对应字体时，这项检查会显示 `SKIP`。

Android 默认使用内置矢量轮廓绘制 `SymbolIcon`，以及默认 MDL2 字体中有对应轮廓的单字符 `FontIcon`。如果应用自带并注册了 Segoe MDL2 Assets，请在首次使用图标前完成注册。显式指定其他字体和 CSS 字体的图标沿用原有文字渲染路径。测试应用不带 MDL2 字体，生命周期探针会检查保存图标能否选用内置轮廓。

Android 默认宿主仍会读取启动配置，但会关闭默认目录下 `appsettings*.json` 的文件监听，避免每次重开界面累积文件监听线程。显式传入 `AppBuilderSettings.ContentRootPath` 或在配置源中指定内容根目录时，沿用 .NET 宿主策略。需要在运行中重载文件时，可通过启动参数 `--hostBuilder:reloadConfigOnChange=true` 或启动前添加的内存配置源启用。自行添加的配置源由应用控制。

同一进程关闭主窗口后，`JaliumUI` 线程会等待下次启动，以便继续在创建主题资源的线程上解析延迟样式。每次重启都会重新创建调度器和执行上下文。应用在关闭时应取消自己的异步任务，并在重开后获取当前窗口的调度器。关闭后的性能检查应观察线程 CPU 时间是否停止增长、旧窗口能否释放以及重新打开时能否响应输入。

Android 13 及以上使用[系统返回回调](https://developer.android.com/guide/navigation/custom-back/predictive-back-gesture)，旧版系统使用 Activity 的返回事件。软键盘可以先处理返回，随后依次检查最上层可关闭弹层、内容对话框和页面。主窗口没有可返回内容时，保留系统默认行为。切到后台时宿主取消监听。

`NavigationWindow` 会根据导航历史自动更新。使用自定义导航栈的 `Window` 子类应在可返回时将 `IsSystemBackNavigationEnabled` 设为 `true`，处理 `Key.BrowserBack` 并将事件标记为已处理。回到根页面后将此属性设为 `false`。测试时分别检查返回键和边缘手势，并在旋转、切换应用后确认一次操作只关闭一层。

Android 依靠系统内存压力回调释放缓存。只有 Windows 会启用工作集清理器，Android 不会通过 `JALIUM_WORKING_SET_TRIM` 或 Gallery 进程名启动定时回收。测试时也要观察离开页面并静置后的 CPU 占用，屏幕停止刷新后仍可能有后台任务在运行。

Android 7 及以上在系统[省电模式](https://developer.android.com/reference/android/os/PowerManager#ACTION_POWER_SAVE_MODE_CHANGED)下将动画时钟限制在每秒 30 帧以内。应用只在前台订阅系统广播，恢复时会重新读取状态，无需轮询。

Android 10 及以上在 Activity 恢复时订阅 [PowerManager 热状态](https://developer.android.com/reference/android/os/PowerManager#addThermalStatusListener(android.os.PowerManager.OnThermalStatusChangedListener))，暂停时解除订阅。系统报告轻度、中度、重度、危急及以上时，动画时钟的上限依次为每秒 60、30、20、15 帧，与省电模式和屏幕刷新率的上限取最小值。关闭省电模式或降温只解除对应的限制。回调本身不会唤醒静止窗口。应用自行启动的计算任务、定时器和视频解码仍需各自控制负载。

Android 上的 `Terminal` 可以用 `Write` 和 `WriteLine` 展示 ANSI 输出。接入本地命令行前先检查 `Terminal.IsShellSupported`。当前 Android 版本没有本地伪终端后端，控件加载时不会启动 shell 进程。

#### 核对两个示例应用的 Release 程序集

Gallery 和 AndroidDemo 默认在 Release 包中分开存放程序集。Mono 可直接映射这些文件，系统在内存不足时可以回收干净的文件页。安装后占用的存储空间会增加。该设置只作用于两个应用，Debug、引用 NuGet 的其他应用和显式指定打包选项的构建沿用各自配置。

在仓库根目录设置好 `ANDROID_NDK_ROOT` 后，可检查签名 APK。把示例文件名换成构建产物的路径。

```bash
python3 eng/android/check-release-assemblies.py Gallery-Signed.apk AndroidDemo-Signed.apk
```

检查覆盖运行时所需的符号、程序集的 PE 文件头及各载荷的 16 KiB 对齐。还应分别验签、检查 APK 的 ZIP 对齐并在设备上启动。升级 Android workload 时请重新运行这些检查。两个项目依赖当前 SDK 在裁剪后提供的程序集项及 [AndroidSkipCompression 元数据](https://github.com/dotnet/android/blob/d549e1d/src/Xamarin.Android.Build.Tasks/Tasks/CollectAssemblyFilesForArchive.cs#L74)。

构建时传入 `-p:AndroidEnableAssemblyCompression=true` 可以回到 SDK 压缩方式，便于同机对比。不要在当前版本上直接把此选项设为 `false`，这会使生成的配置库缺少运行时要求的 `compressed_assembly_count` 符号，应用在启动时就可能退出。详见 [dotnet/android #13247](https://github.com/dotnet/android/issues/13247)。

#### 收集一次 Android 问题复现的记录

如果还不清楚机型、系统版本和触发步骤，可以用 [一次采集脚本](../eng/android/capture-session.py) 生成一个本地 JSON 文件。电脑需要 Python 3 和 adb。连接一台已授权调试的设备，打开应用，在仓库根目录任选一个命令。

```bash
python3 eng/android/capture-session.py gallery
python3 eng/android/capture-session.py demo
```

其他应用把最后一个参数换成包名。连接多台设备时加 `--serial SERIAL`。按终端提示先静置约 15 秒，重复操作约 30 秒，再停止操作约 15 秒。三段是操作提示，脚本不会读取屏幕来判断用户做了什么。报告保存在当前目录，使用 `--output 文件名.json` 可指定一个新文件。

- 文件包含机型、系统和应用版本、主进程 PID、CPU、PSS、系统热状态和可读的电池读数。旧系统或受限设备上，读不到的值为 `null`。电池温度和系统热状态都不能直接代表机身表面温度。
- `device.mem_total_kib` 和 `device.mem_available_kib` 为开始采集时系统报告的总内存与可用内存。各采样点的 `mem_available_kib` 也来自系统，单位为 KiB。可用值可能随其他应用变化，不能单凭这个读数判定系统回收。
- 在 Android 11 及以上系统上，`recent_exits_before` 最多保留采样前五条主进程退出记录。如果进程在采样中消失，`matching_exit` 只关联采样开始后新增、时间可读且 PID 匹配的记录。没有匹配项时保留空值。仅凭进程切换不能判定闪退。
- 进程已退出时也可以运行。脚本保留可用的版本和历史信息并以非零状态结束。中途失联或按 Ctrl+C 结束采样时会保留已完成的数据。文件不含设备序列号、屏幕内容、输入内容、完整日志或异常堆栈。脚本不上传文件，分享前请先检查内容。

如果应用一打开就退出、启动很慢，或按返回后意外离开，请保留原包，记下手机上显示的时间。无需反复启动应用，在获得调试授权后，尽快执行对应的命令。

```bash
python3 eng/android/capture-session.py gallery --startup
python3 eng/android/capture-session.py demo --startup
```

启动检查不启动应用。执行启动检查，或常规采集出现 `no_single_process` 或 `process_changed` 时，脚本会在设备端筛选近期事件。每类最多保存 5 条。仅记录设备时间和事件类型，启动事件另含系统报告的耗时。正常完成性能采样时不会读取这些日志。

- `recent_problem_events` 记录目标主进程的崩溃和无响应事件。
- `recent_activity_events` 只匹配目标包。`activity_launch` 的 `duration_ms` 是系统记录的单次 Activity 启动耗时，未必等于应用提交首帧或可以交互的时间。`finish_requested` 表示系统记录了 `app-request` 结束请求，正常返回也可能出现。即使进程仍在，页面也可能已关闭。用 `--startup` 单独检查这两种情况，结合复现时间判断。不保留页面名、任务编号和原始原因。
- `recent_process_events` 记录主进程启动、系统请求结束进程、进程死亡，以及同包 Activity 因进程在保存状态前死亡而结束的事件（`state_not_saved`）。这类记录有助于排查切回应用时重新加载或丢失页面的情况。手动关闭、系统回收等操作也会留下记录，不能直接归为闪退。
- `recent_managed_events` 只在主进程启动和死亡记录能够配对时检查这段时间内的 Mono 致命异常。标签 `mono_out_of_memory`、`mono_timeout`、`mono_unhandled` 分别表示内存不足、超时和其他未处理异常。部分系统发生此类退出时不会留下 `am_crash`。不保存异常名称、正文或用于配对的进程号。

事件没有可靠的版本关联，也不用于推断 `matching_exit`。请按手机上的复现时间核对。系统缓冲区可能被覆盖，权限或日志格式也可能限制读取。空数组表示没有识别到匹配项，`null` 表示未能取得数据。

`base_apk_hash` 是当前已安装基础 APK 的摘要。默认使用 SHA-256，部分旧系统仅支持 SHA-1。按 `algorithm` 指定的算法和同一份安装包对照，可以区分版本号相同的构建。这个字段只用于辨认版本，不验证应用签名。拆分安装时该摘要不含其他拆分文件。系统不允许读取时显示 `null`。此模式同样只写本地文件，不收集完整日志或异常正文。


#### 在真机上排查持续高负载

先打开待测应用，再用 Python 3 和 adb 运行以下命令。将序列号和包名换成实际值。脚本只读取采样数据，不会安装或重启应用，也不会截屏、记录输入或修改系统设置。

```bash
adb devices
python3 eng/android/measure-runtime.py emulator-5554 jalium.ui.gallery.android --interval 10 --count 6
```

建议在同一设备、相近起始温度、亮度和充电状态下，分别测试静置、连续滚动和退回桌面。脚本先打印起始值，再按间隔逐行输出 JSON。主进程退出或更换时脚本报错停止，需结合崩溃记录区分退出、系统回收和闪退。

- `cpu_percent_one_core` 是整个应用主进程在该区间的 CPU 用量，100 表示占满一个核心。首行还没有区间。`cpu_clock_source` 优先为 `getconf`，旧系统会用新进程启动时刻与系统运行时间估算时钟频率（`proc_estimate`）。若只能从 `ps` 读取整秒 CPU 时间，`cpu_clock_resolution_s` 为 1，请延长采样间隔。
- `pss_kib` 是主进程的比例分摊内存。一次峰值不足以判定泄漏，应观察重复操作和静置后的趋势。
- `low_power_setting` 记录系统全局设置 `low_power` 的读数，1 表示开启，0 表示关闭，无法识别时为 `null`。应用通过 PowerManager 获取实际省电状态。比较连续动画的 CPU 负载时请同时记录省电设置与热状态。
- `thermal_status` 是系统报告的热状态级别，`battery_c` 是电池温度（摄氏度），与芯片、机壳温度有区别。系统未提供或拒绝读取的字段显示为 `null`。模拟器只用于验证回调、负载变化和稳定性，不能估算真机温升。

#### 在闪退后查看系统退出记录

如果问题只在连续操作后偶发，建议在复现前启动采样并打开 `--capture-exit`。下面的命令会在初次采样后最多再采集 120 次，每次采样前等待 5 秒。

```bash
python3 eng/android/measure-runtime.py emulator-5554 jalium.ui.gallery.android --interval 5 --count 120 --capture-exit > android-samples.jsonl
```

脚本在开始时读取一次退出记录。主进程消失或更换时，它会在文件末尾写入 `event=process_changed` 的 JSON 行并以非零状态退出。只有包名、主进程 PID 均匹配，且相同 PID 和设备时间的记录在开始时未出现过，才会填入 `exit`。系统不支持、无权限或记录尚未写入时，该字段为 `null`。手动关闭、系统回收也会导致进程变化。设备断连时无法判断应用状态，请同时查看终端错误信息。

Android 11 及以上系统可在应用已经退出时查询最近五条可读取的主进程记录。建议在复现后、重新安装应用前运行。

```bash
python3 eng/android/measure-runtime.py emulator-5554 jalium.ui.gallery.android --exit-history
```

按设备时间和 PID 对照复现时段，查看 [Android 记录的退出原因](https://developer.android.com/reference/android/app/ApplicationExitInfo)。更新应用、强行停止和系统回收也会留下记录。脚本只输出包名、API 级别、时间、PID、原因和状态码，省略描述、堆栈及日志。没有可读取的记录时会明确提示，无法据此排除闪退。

#### 在设备上检查 Activity 回收

用待测的本地包源构建 `tests/Jalium.UI.NuGetTest.Android` 时添加 `-p:JaliumAndroidLifetimeProbe=true`，将生成的 APK 安装在已解锁、支持 `adb shell wm user-rotation` 的测试模拟器上。普通构建会排除探针。以下命令只重启测试应用，临时切换屏幕方向，并在结束时恢复原来的旋转设置。

```bash
python3 tests/Jalium.UI.NuGetTest.Android/check-activity-lifetime.py emulator-5554
```

脚本默认旋转 24 次，再关闭窗口并重开 4 次，检查 PID 保持不变。F10 检查界面线程响应，F11 关闭主窗口，F12 让测试应用在后台线程执行回收检查。默认两次检查分别应得到 `total=25 live=1 watchers=0 windows=1/1` 和 `total=29 live=1 watchers=0 windows=1/5`。total 为累计创建的 Activity 数，live 为回收后仍有引用的 Activity 数，watchers 为当前 .NET 文件监听线程数。windows 显示仍有引用的主窗口数和累计创建数，旋转时应复用同一个主窗口。使用 `--restarts 0` 可以只测旋转。此检查不测量真实设备温度。

若首次回收时多留下一个 Activity 或窗口，脚本打印 `PENDING` 并让同一进程再检查一次。第二次仍超过预期就失败。出现文件监听线程、窗口创建总数不符或留下多个旧实例时直接失败。请保留完整输出以区分延迟回收和持续保留。

重开时，探针还会验证 UI 线程身份保持不变、旧调度器已退出、新宿主没有继承上次写入的 `AsyncLocal`，并再次创建使用主题的 `SymbolIcon`。要快速检查这条路径，可在上面的命令末尾添加 `--rotations 2 --restarts 1`。

若当前原生库没有 Android 通知辅助接口，`SystemNotificationManager.IsSupported` 会返回 `false`。探针会验证此时初始化、显示、隐藏、按标签移除和清空通知都能正常返回。返回的句柄仅供调用方清理状态，不代表通知已送达。应用应按 `IsSupported` 控制通知入口。支持系统通知时，探针跳过这项测试。

#### 反复熄屏后检查绘图表面

在专用的 Android 9 模拟器上安装同一个生命周期探针 APK，保持屏幕点亮且未设置安全锁屏。下面的脚本会重启测试应用，并让模拟器熄屏、唤醒 4 次。测试期间不要切换应用。

```bash
python3 tests/Jalium.UI.NuGetTest.Android/check-surface-resume.py emulator-5554
```

Android 9 上曾出现第二次唤醒后窗口已恢复，但应用的 `SurfaceView` 图层没有重新出现的情况。在该版本上，每轮都要确认旧图层在熄屏时消失，唤醒后出现应用的绘图图层，原进程能响应 F10。Android 8.1 模拟器可能在熄屏时仍列出原图层，脚本会检查显示电源已关闭，并要求在唤醒后看到新图层、原图层消失。脚本依赖模拟器的 SurfaceFlinger 图层列表和探针日志，无法判断帧内像素是否正确。还需在实际应用中观察动画能否继续、输入框能否显示并接受输入。

#### 验证同尺寸恢复时的输入框滚动位置

在专用 ARM64 模拟器上安装 AndroidDemo，使用竖屏 720 × 1360、280 dpi，打开系统屏幕键盘，关闭安全锁屏。下面的命令会重新启动示例、输入测试数字并滚动表单，随后切到桌面再返回，最后熄屏并唤醒模拟器。请勿在日常使用的设备上运行。

```bash
python3 eng/android/check-editor-resume.py emulator-5554
```

脚本通过 SurfaceFlinger 的呈现时间戳检查光标。输入框可见时应有闪烁帧。收起键盘并滚出视口后，页面稳定下来应停止绘制。同尺寸恢复后也应保持静止，手动滚回输入框后应恢复闪烁。检查期间保持同一进程。镜像需支持读取应用绘图图层和帧时间戳，屏幕尺寸、密度或示例布局不同会影响触摸坐标。

### 6.4 说明

- `browser`、`core`、`platform`、`software`、`d3d12` 后端可以作为手动构建目标。
- `vulkan` 后端依赖 Vulkan SDK；未安装时会报 `vulkan/vulkan.h` 缺失。
- Android 的 `text` 后端使用自带的字体引擎，无需运行 `build-android-deps.sh`。
- 在普通 PowerShell 里直接跑 CMake/NMake，不保证具备完整的 `rc` / `mt` / MSVC 环境。

## 7. 当前支持矩阵

| 目标 | 状态 | 备注 |
| --- | --- | --- |
| `dotnet restore .\Jalium.UI.slnx` | 可以 | 加 `-p:GenerateAssemblyInfo=true` |
| `Jalium.UI.Input` | 可以 | |
| `Jalium.UI.Media` | 可以 | |
| `Jalium.UI.Interop` | 可以 | |
| `Jalium.UI.Controls` | 可以 | |
| `Jalium.UI.Xaml` | 可以 | |
| `Jalium.UI.Gpu` | 可以 | |
| `src\native\Jalium.Native.sln` | 部分 | `vulkan` 需 Vulkan SDK，Android 请用下方脚本构建 |
| `src\native\build-android.sh` | 可以 | 需 Android NDK，输出到 `out/android-package/` |
| `Jalium.UI.Build` | 需 MSBuild | 不建议用 `dotnet build` |
| `src\packaging\Jalium.UI\` | 可以 | 主 metapackage |
| `src\packaging\Jalium.UI.Desktop\` | 可以 | Windows 桌面包 |
| `src\packaging\Jalium.UI.Android\` | 可以 | Android 包 |
| `tests\Jalium.UI.Tests\` | 可以 | xUnit 测试套件 |

## 8. 给用户的最小操作建议

如果你要把这套流程发给用户，建议只给下面这组最小步骤：

1. 安装 `.NET 10 SDK`
2. 安装 Visual Studio C++ 工作负载
3. 安装 Vulkan SDK
4. 在仓库根目录创建 `packages\build`
5. 执行 `dotnet restore .\Jalium.UI.slnx -p:GenerateAssemblyInfo=true`
6. 按顺序执行 `Input`、`Media`、`Interop`、`Controls`、`Xaml`
7. 如需 native，用 `MSBuild` 执行 `src\native\Jalium.Native.sln`
8. 如需 Android native，执行 `bash src/native/build-android.sh all`

不要承诺：

- "整仓一定能一键编过"
- "只要装好 SDK 就行"
- "不需要 Visual Studio / MSBuild / C++ 工具链"

这些承诺和当前仓库实际状态不一致。
