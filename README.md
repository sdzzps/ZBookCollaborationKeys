# ZBook Collaboration Keys

[English](README.en.md)

这是一个为 HP ZBook 编写的 Windows 小工具，让笔记本自带的共享屏幕、接听和挂断键可以控制会议软件。平时，您也可以用这三颗键截图、播放或暂停媒体。

<img src="assets/collabKeys.png" width="240">

惠普原生的驱动程序只适配Lync和Skype for Business等程序。这个工具目前实现了Zoom Meetings 和微信的控制。

双击程序后，它会在后台运行，并在 Windows 通知区域显示一个由白、绿、红三颗键帽组成的图标。

## 按键功能

| 场景 | 共享键 | 接听键 | 挂断键 |
| --- | --- | --- | --- |
| 日常使用 | 打开 Windows 截图工具 | 播放或继续。已在播放时切回播放器窗口 | 暂停。再次按下时最小化该媒体的窗口 |
| 收到 Zoom 即时会议邀请或微信来电 | 截图 | 加入会议或接听 | 拒绝 |
| Zoom 会议中 | 打开共享选择器，或停止本机共享 | — | 离开会议 |
| 微信通话中 | 截图 | — | 挂断 |

只打开会议应用、还没有来电或入会时，按键仍用于日常操作。Zoom 主持人按挂断键会打开原生离会菜单，可以选择离开或结束会议。

截图浮窗打开时，白灯闪烁。再按一次共享键可截取全屏。Zoom 正在共享您自己的屏幕或窗口时，白灯常亮。来电时绿灯快速闪烁，接通后绿灯常亮。

日常使用时，Windows 当前选中的媒体在后台播放，绿灯闪烁。媒体暂停或停止时，红灯闪烁。切回播放窗口后，红绿灯熄灭。

## 支持的设备和应用

- 已验证的设备为 **HP ZBook Studio x360 G5**，运行 Windows 11。
- 支持 **Zoom Meetings** 和 **电脑版微信**。请保留 HP 原厂会议键组件和 HP CASL Framework。

## 启动和退出

1. [从源码构建](AGENTS.md#从源码构建)，生成 `build/ZBookCollaborationKeys.exe`。
2. 双击 `ZBookCollaborationKeys.exe` 即可启动。若图标收在通知区域的折叠菜单里，点击任务栏右下角的上箭头即可找到它。
3. 用左键或右键点击通知区域图标，选择「退出程序」。退出时会清除三盏指示灯。您也可以在 EXE 所在目录打开 PowerShell，运行以下命令。

   ```powershell
   Start-Process .\ZBookCollaborationKeys.exe -ArgumentList '--stop' -Wait
   ```

强制结束进程时，Windows 会立即停止程序。若灯仍亮着，下次启动程序会清除之前的灯态。

程序默认不写日志。如需排查问题，先退出正在运行的实例，再用 `--log` 启动。日志写在 EXE 同目录，达到约 1 MiB 时轮转，只保留当前日志和上一份。

## 登录时自动启动

将 EXE 放在固定目录。按 **Win + R**，输入 `shell:startup`，在打开的文件夹内创建指向该 EXE 的快捷方式。删除快捷方式即可取消自动启动。
