## 下载哪个

| 你的系统 | 下载（点文件名直接下载） |
|---|---|
| Windows 10/11 x64，安装版 | [`Video2Subtitle-{version}-win-x64-setup.exe`](https://github.com/{repo}/releases/download/{tag}/Video2Subtitle-{version}-win-x64-setup.exe) |
| Windows 10/11 x64，免安装 | [`Video2Subtitle-{version}-win-x64.7z`](https://github.com/{repo}/releases/download/{tag}/Video2Subtitle-{version}-win-x64.7z) |
| Linux x64（`uname -m` 显示 `x86_64`） | [`v2s-{version}-linux-x64.tar.gz`](https://github.com/{repo}/releases/download/{tag}/v2s-{version}-linux-x64.tar.gz) |
| Linux ARM64（`uname -m` 显示 `aarch64`） | [`v2s-{version}-linux-arm64.tar.gz`](https://github.com/{repo}/releases/download/{tag}/v2s-{version}-linux-arm64.tar.gz) |

- Windows 的两个文件内容相同，都有图形界面 `Video2Subtitle.App.exe` 和命令行 `v2s.exe`，选一个就行。安装器带开始菜单快捷方式和卸载，可以只为自己安装，不用管理员权限。便携版解压即用，Windows 10 要用 [7-Zip](https://www.7-zip.org/) 解压。
- Linux 包只有命令行 `v2s`，没有图形界面。
- macOS 暂不提供，可以在 Apple 芯片的 Mac 上自己编译，见[开发指南](https://github.com/{repo}/blob/{tag}/docs/development.md)「打包发布」。
- 都是自包含版本，不用另装 .NET。另外需要 ffmpeg 和 OpenRouter 密钥，见 [README](https://github.com/{repo}/blob/{tag}/README.md#需要准备)。
- 程序没有代码签名，Windows 第一次运行可能提示「Windows 已保护你的电脑」，点「更多信息」→「仍要运行」。
- [`SHA256SUMS.txt`](https://github.com/{repo}/releases/download/{tag}/SHA256SUMS.txt) 是各文件的 SHA-256 校验值。

### Which file to download

| Your system | Download (click to download) |
|---|---|
| Windows 10/11 x64, installer | [`Video2Subtitle-{version}-win-x64-setup.exe`](https://github.com/{repo}/releases/download/{tag}/Video2Subtitle-{version}-win-x64-setup.exe) |
| Windows 10/11 x64, portable | [`Video2Subtitle-{version}-win-x64.7z`](https://github.com/{repo}/releases/download/{tag}/Video2Subtitle-{version}-win-x64.7z) |
| Linux x64 (`uname -m` prints `x86_64`) | [`v2s-{version}-linux-x64.tar.gz`](https://github.com/{repo}/releases/download/{tag}/v2s-{version}-linux-x64.tar.gz) |
| Linux ARM64 (`uname -m` prints `aarch64`) | [`v2s-{version}-linux-arm64.tar.gz`](https://github.com/{repo}/releases/download/{tag}/v2s-{version}-linux-arm64.tar.gz) |

Both Windows files contain the same app (`Video2Subtitle.App.exe`) and command-line tool (`v2s.exe`). The Linux packages contain only the command-line tool. No macOS build is provided; you can build one yourself on an Apple silicon Mac. Everything is self-contained, so you don't need to install .NET, but you do need ffmpeg and an OpenRouter key. See the [README](https://github.com/{repo}/blob/{tag}/README.en.md#requirements).
