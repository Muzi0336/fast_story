# 八线软件管家（FastStore8）

一个单文件、免安装的 Windows 软件商店小工具：用多线程分段下载，目录同时接 winget 官方库和联想应用商店（火绒应用商店同源）的软件库，专门补上国产软件。

整个程序只有一个 exe，双击即用，不写注册表、不装服务；配置跟着 exe 走。

## 功能

- **下载**：把文件切成 1–8 MB 的小分片，多条连接抢着领，单条连接被 CDN 限速只影响一个分片；整体卡死 7 秒自动断线重连。线程数可在设置里填 4–32。
- **下载页（内嵌）**：排在软件库前面，每个任务一行，支持暂停/继续、取消、打开文件、全部暂停、清除已完成；同时运行的任务数量不限，每个任务各自使用设置的线程数。
- **自动检测更新**：启动后自动用 `winget list` 和联想库逐个比对本机软件，主页直接列出可更新的软件。
- **双源软件库**：`winget search` + 联想库（`lestore.lenovo.com`，与火绒应用商店同一套接口）。联想库直链按需现取，签名链接不会过期。
- **安装包管理**：下载完成按设置自动打开安装包；默认 7 天后自动删除本程序下载过的安装包，不动目录里的其它文件。
- **忽略更新**：可忽略本次或永久忽略，已忽略页可恢复；同一个软件在联想库和 winget 里各有一条时按软件名合并，不会出现两条重复。
- **多选更新**：软件库列表可多选，右键「一键更新选中的全部」一次性全部排进下载页。
- **便携**：配置写在 exe 同目录的 `八线软件管家.json`，日志只在内存里，不写 AppData、不写日志文件。

## 编译

只依赖 .NET SDK 自带的 Roslyn，不需要 Visual Studio，也没有 NuGet 依赖。

```powershell
# 在仓库根目录
pwsh .\build.ps1
```

脚本会用 `dotnet` 找到 SDK 里的 `csc.dll`，引用系统自带的 .NET Framework 4.8 程序集，产出 `八线软件管家.exe`（单文件，无依赖，Win7 以上/所有 Windows 均可运行）。

也可以手动编译：

```powershell
$csc = "C:\Program Files\dotnet\sdk\<版本>\Roslyn\bincore\csc.dll"
& dotnet $csc /nologo /nostdlib+ /target:winexe /platform:anycpu /optimize+ `
  /out:八线软件管家.exe /win32manifest:app.manifest `
  /r:"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\mscorlib.dll" `
  /r:"...\System.dll" /r:"...\System.Core.dll" /r:"...\System.Drawing.dll" `
  /r:"...\System.Windows.Forms.dll" /r:"...\System.Web.Extensions.dll" `
  /r:"...\System.Net.Http.dll" FastStore8.cs
```

## 技术要点

- **联想库接口**：请求体 AES-CBC 加密（PKCS7，key/IV 均为 `65023EC4BA7420BB`），包成 `{"data":"..."}` POST 到
  `/api/webstorecontents/search/contents`、`/api/webstorecontents/app/details`、`/api/webstorecontents/download/getDownloadUrl`，
  需要带 `Origin` / `Referer: https://lestore.lenovo.com`。
- **winget 调用**：走 `winget search / list / show --accept-source-agreements --disable-interactivity`，解析表格用多空格切分，过滤 `Unknown` 之类的无效版本号。
- **界面**：WinForms，页签与底栏按实际尺寸布局（不用 Dock，避免底栏压住各页底部按钮），高 DPI 清单内嵌。

## 目录

```
FastStore8.cs      全部源码（单文件程序）
app.manifest       内嵌清单：DPI 感知 + asInvoker
build.ps1          一键编译
```

## 说明

- 本程序只是调用 winget 与联想库的公开接口，不修改任何商店客户端。
- 下载的安装包来自软官方 CDN，建议安装前确认来源。
