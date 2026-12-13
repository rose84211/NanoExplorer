NanoExplorer 0.9.10  使用说明
==================================================

一、系统要求
  · Windows 10 / 11（64 位）
  · 不需要管理员权限：打开方式接管、开机启动都只写当前用户（HKCU）
  · Windows 7 / 8.1 需先安装 .NET Framework 4.8

二、安装（推荐）
  0. 包内文件名是英文（中文名在 zip 里容易解压成乱码）：
       install.cmd = 安装     uninstall.cmd = 卸载     README.txt = 本说明
  1. 把压缩包解压到任意目录，不要在压缩包里直接双击
  2. 若程序来自网络，先右键 NanoExplorer.exe → 属性 → 勾选"解除锁定"
  3. 双击 install.cmd（= 安装），它会：
       检查 .NET Framework 4.8
       复制到 %LOCALAPPDATA%\Programs\NanoExplorer
       注册"双击文件夹 / 盘符 / 此电脑 用 NanoExplorer 打开"
       创建桌面与开始菜单快捷方式
       询问是否开机启动
  4. 安装完会自动启动

三、便携用法（不安装）
  直接双击 NanoExplorer.exe 就能浏览文件；只是"双击文件夹"仍由系统资源管理器打开。
  想让系统调起它、但不建快捷方式：命令行执行
      NanoExplorer.exe /register
  还原：NanoExplorer.exe /unregister

四、关窗不会退出（重要）
  关闭窗口后程序留在托盘继续运行 —— 只有这样，Win+E、微信"打开所在文件夹"
  才会被接管。程序彻底退出后，这些请求会回到系统资源管理器。
  · 托盘图标：双击 = 打开主窗口
  · 托盘右键：打开主窗口 / 接管系统文件管理器窗口 / 退出 NanoExplorer
  · 真正退出：托盘菜单「退出 NanoExplorer」，或 Shift + 点关闭按钮
  · 想关窗即退出：右上角设置菜单→ 关闭窗口时留在托盘（取消勾选）

五、接管范围
  已接管
    · 双击文件夹、盘符、"此电脑"图标
    · Win+E 打开的资源管理器窗口
    · 微信"打开所在文件夹"、浏览器"在文件夹中显示"
    · 资源管理器把 zip/cab 当文件夹打开的窗口（可直接浏览压缩包内容）
  不接管
    · 回收站、控制面板等虚拟位置，仍交给系统
    · .zip 关联到 Bandizip / 7-Zip / WinRAR 时，左键仍由那个软件打开
      （那是它自己的文件关联，本程序不抢）

六、卸载
  双击 uninstall.cmd（= 卸载）：还原系统默认打开方式、移除开机启动、删除快捷方式与程序文件。
  也可以先在程序里 右上角设置菜单→ 还原为系统默认，再手工删除目录。

七、出问题时看日志
  %APPDATA%\NanoExplorer\app.log       启动、接管判定、钩子状态
  %APPDATA%\NanoExplorer\error.log     异常堆栈
  重点两行：
      启动 NanoExplorer x.y.z | 64 位进程=…
      接管配置: 系统窗口接管=… 钩子运行=… 关窗留托盘=…

八、Everything 全盘搜索（可选，推荐）
  NanoExplorer 自带两种搜索方式，右上角设置菜单 → 文件搜索 可切换：
    · 自动（推荐）：检测到 Everything 正在运行且索引可用时，直接把查询交给
      Everything，内置索引会被卸载，本程序不再常驻几百万条文件名。
    · 仅内置索引：不依赖任何第三方程序，但全盘索引会占用较多内存。
  Everything 需要单独安装并保持运行；NTFS 全盘索引通常需要以管理员身份运行，
  或安装 Everything 服务。没装 / 没运行 / 索引为空时，程序会自动回退内置索引，
  设置菜单里会写明当前实际用的是哪一个。
  内置的 Everything64.dll / Everything32.dll 只是官方 SDK（MIT 许可），
  不会自动安装或启动 Everything。

九、SmartScreen 提示
  程序未做代码签名，首次运行可能提示"Windows 已保护你的电脑"：
  点"更多信息" → "仍要运行"。
