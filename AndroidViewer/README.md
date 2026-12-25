# Android 查看器

[下载 1.3.0 签名 APK](https://github.com/SunUnityTools/GameViewCast/releases/download/v1.3.0/GameViewCast-1.3.0.apk)。安装后在 Unity 点 **开始投屏 → 绑定手机**，用 App 扫码一次即可自动重连。详见[操作指南](../Packages/com.sun.game-view-cast/README.md)。

## 画质与触控

搭配 1.3.0 插件，点右上角 **画质** 即可在极速、流畅、均衡、UI 高清、跟随电脑之间切换。默认流畅，支持查看显示帧率。进入 Play 且 Game 获得焦点时，默认自动启用触控。按一次系统返回键可退出触控并调档。只想看画面时，在画质菜单取消 **Play 时自动触控**。

沿用 1.2.0 的绑定记录。连接旧插件时自动回退到逐帧请求，画质由电脑控制。

## 本地构建

打开仓库根目录，在 Windows 当前用户的 PowerShell 7 下运行以下命令。

```powershell
pwsh -File .\AndroidViewer\build.ps1
```

构建使用 Unity 6000.5.7f1 附带的 OpenJDK 17、Android SDK 36 和 Build Tools 36.0.0，其他安装位置可传入 `-Jdk`、`-Sdk` 和 `-BuildTools` 参数。产物位于 `AndroidViewer/build/`。最低 Android 7.0，包名 `com.sun.gameviewcast`。

首次构建创建本地签名，后续构建复用它。请保留 `AndroidViewer/.signing/` 并安全备份。密码文件由 Windows DPAPI 保护，仅原电脑上的原用户可直接复用。密钥和构建目录均不进 Git。换签名后无法覆盖安装原版，发布升级需要保留原签名并递增 Manifest 的 versionCode。

本地相机识别使用 [ZXing Core 3.5.3](https://github.com/zxing/zxing/tree/zxing-3.5.3)，依赖和 Apache 2.0 许可在 libs 目录，许可同步包含在 APK。仅申请相机和网络权限。相机仅在扫码时使用，也可粘贴链接。客户端只接收私有 IPv4 的投屏链接，不跟随重定向。HTTP 报文未加密，请仅用于可信局域网。
