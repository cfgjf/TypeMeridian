# <img src="assets/app-icon.svg" width="36" alt=""> 墨衡 · TypeMeridian

轻量级 Windows 本地字体管理器，支持截图找字和临时启用。

*Lightweight Windows font manager. Match local fonts from screenshots and activate them on demand.*

**[下载 Windows x64 便携版](https://github.com/cfgjf/TypeMeridian/releases/latest)** · [运行环境](#下载与运行) · [图片找字](#图片找字) · [GPLv3](LICENSE)

![墨衡浅色字库界面，用同一句话对比不同字体，并筛选完整覆盖的字面](assets/screenshots/library.png)

## 下载与运行

1. 在 [Releases](https://github.com/cfgjf/TypeMeridian/releases) 页面下载文件名以 `-win-x64.zip` 结尾的便携包。
2. 完整解压到可写文件夹，运行 `TypeMeridian.App.exe`。请保留同目录下的其他文件。
3. 首次启动会收录 Windows 系统和个人安装的字体。把自己的字体文件夹拖入窗口，或按 `Ctrl+O` 添加目录。

| 用途 | 运行环境 |
| --- | --- |
| 启动墨衡 | [.NET 10 桌面运行时](https://dotnet.microsoft.com/zh-cn/download/dotnet/10.0)（Windows x64） |
| 图片找字 | [Microsoft Visual C++ v14 可再发行程序包](https://learn.microsoft.com/zh-cn/cpp/windows/latest-supported-vc-redist?view=msvc-170)（x64） |

缺少运行库时会弹出提示。若提示缺少 `VCRUNTIME140.dll`，安装或修复上表中的 Visual C++ 运行库后重新打开墨衡。暂不安装仍可管理和预览字体。

## 浏览与试字

- **按目录管理**　支持 TTF、OTF、TTC 和 OTC，保留原有文件夹层级。新增或移走字体后按 `F5` 刷新。移除目录会保留原文件。
- **查找与对比**　按 `Ctrl+K` 搜索字体名、拼音或文件名。展开家族对比不同字重，点星标收藏常用款。
- **检查缺字**　把译文粘贴到试排栏，勾选「完整覆盖」筛掉缺字的字体。双击字体查看字符集覆盖、版本和许可信息。
- **临时启用**　点单款字体的开关或目录旁的文件夹图标。留在托盘时继续生效，退出墨衡时停用。部分设计软件需要重新打开才能刷新字体列表。

## 图片找字

1. 按 `Ctrl+V` 粘贴截图，按顺序选取 1～10 个清晰的字，跳过标点。分框不准时可手动框选。
2. 点「下一步」，核对或手动输入对应文字，点「找字」。
3. 逐字对照原图和候选，点「字体对比」换上自己的译文试排。

![墨衡深色找字界面，逐字对照截图中的“风里藏着夏天”和本地候选字体](assets/screenshots/finder.png)

匹配在本机完成，未启用的字体也能参与。原字体不在库中时，会显示相近候选，请结合笔画和字重自行判断。

## 清理重复字体

点「总字库」旁的「…」进入「重复字体」。只有内容相同的文件可以清理，同名但内容不同的字体仅供对照。

> **清理前请核对保留路径。** 自定义目录里的副本移入回收站。已安装字体默认不勾选，手动勾选并确认后会永久卸载。字体集合按整个文件处理。

## 更新便携版

在「设置 → 关于墨衡」检查更新，或点「从本地更新」选择新版便携 ZIP，无需解压。启动时自动检查默认关闭。更新会停用临时字体并重启，请先保存正在编辑的文档。

设置、收藏和默认索引保存在程序旁的 `UserData` 文件夹。可在设置中单独更改索引位置。手动换目录升级时，请先退出墨衡，保留原来的 `UserData`。

<details>
<summary>从源码构建</summary>

在 Windows x64 上安装 .NET 10 SDK 和 PowerShell 7，在仓库根目录运行

```powershell
pwsh -NoProfile -File .\tools\build.ps1 -Package
```

便携包生成在 `artifacts/packages/`。使用 `-TestUpdate` 代替 `-Package` 可独立验证更新与回滚。完整字库回归需要另备测试字体和样张。

</details>

## 许可

© 2026 cfgjf。墨衡按 [GNU GPL 第 3 版](LICENSE)（GPL-3.0-only）开源。

第三方组件的许可声明随便携包放在 `Licenses` 目录。墨衡不附带字库，字体的使用与分发以各自授权为准。

---

*本项目由个人不定期维护，更新和回复可能不够及时，敬请谅解。*
