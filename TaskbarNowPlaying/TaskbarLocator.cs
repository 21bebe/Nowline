namespace Nowline;

internal sealed record TaskbarInfo(
    IntPtr Monitor,
    Native.RECT MonitorRect,
    IntPtr Taskbar,
    Native.RECT TaskbarRect,
    double Scale,
    bool TaskbarOnScreen);

internal static class TaskbarLocator
{
    public static List<(IntPtr Handle, Native.MONITORINFOEX Info)> Monitors()
    {
        var list = new List<(IntPtr, Native.MONITORINFOEX)>();
        Native.EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref Native.RECT _, IntPtr _) =>
        {
            var mi = new Native.MONITORINFOEX { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Native.MONITORINFOEX>() };
            if (Native.GetMonitorInfo(h, ref mi)) list.Add((h, mi));
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>指定モニターのタスクバーを探す。見つからなければ null。</summary>
    public static TaskbarInfo? Locate(string device)
    {
        var monitors = Monitors();
        if (monitors.Count == 0) return null;

        var m = monitors.FirstOrDefault(x => string.Equals(x.Info.szDevice, device, StringComparison.OrdinalIgnoreCase));
        if (m.Handle == IntPtr.Zero) m = monitors.FirstOrDefault(x => (x.Info.dwFlags & Native.MONITORINFOF_PRIMARY) != 0);
        if (m.Handle == IntPtr.Zero) m = monitors[0];

        var taskbar = FindTaskbar(m.Handle);
        if (taskbar == IntPtr.Zero || !Native.GetWindowRect(taskbar, out var tr)) return null;

        double scale = Native.GetDpiForMonitor(m.Handle, 0, out uint dpi, out _) == 0 ? dpi / 96.0 : 1.0;
        var mr = m.Info.rcMonitor;
        int visibleHeight = Math.Min(tr.Bottom, mr.Bottom) - Math.Max(tr.Top, mr.Top);
        // 自動で隠す設定で引っ込んでいる、または引っ込む途中のときは「見えていない」扱い
        bool onScreen = Native.IsWindowVisible(taskbar) && tr.Height > 0 && visibleHeight >= tr.Height - 2;

        return new TaskbarInfo(m.Handle, mr, taskbar, tr, scale, onScreen);
    }

    static IntPtr FindTaskbar(IntPtr monitor)
    {
        var primary = Native.FindWindowEx(IntPtr.Zero, IntPtr.Zero, "Shell_TrayWnd", null);
        if (primary != IntPtr.Zero && Native.MonitorFromWindow(primary, Native.MONITOR_DEFAULTTONEAREST) == monitor)
            return primary;

        IntPtr h = IntPtr.Zero;
        while ((h = Native.FindWindowEx(IntPtr.Zero, h, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero)
        {
            if (Native.MonitorFromWindow(h, Native.MONITOR_DEFAULTTONEAREST) == monitor) return h;
        }
        return IntPtr.Zero;
    }

    /// <summary>
    /// 重なり順を上から見て、タスクバーより上にモニター全体を覆うウィンドウ（全画面のゲームや動画）があるかを調べる。
    /// あわせて、タスクバーが自分のウィンドウより上に来ていないか（積み直しが必要か）も返す。
    /// </summary>
    public static (bool Covered, bool TaskbarAboveWidget) CheckZOrder(IntPtr taskbar, Native.RECT mon, IntPtr widget, IntPtr other)
    {
        bool seenWidget = false;
        for (var h = Native.GetTopWindow(IntPtr.Zero); h != IntPtr.Zero; h = Native.GetWindow(h, Native.GW_HWNDNEXT))
        {
            if (h == taskbar) return (false, !seenWidget);
            if (h == widget)
            {
                seenWidget = true;
                continue;
            }
            if (h == other) continue;
            if (!Native.IsWindowVisible(h) || Native.IsIconic(h) || Native.IsCloaked(h)) continue;
            if ((Native.GetWindowLong(h, Native.GWL_EXSTYLE) & Native.WS_EX_TRANSPARENT) != 0) continue; // クリック透過のオーバーレイは無視
            if (!Native.GetWindowRect(h, out var r)) continue;
            if (r.Left <= mon.Left && r.Top <= mon.Top && r.Right >= mon.Right && r.Bottom >= mon.Bottom)
                return (true, false);
        }
        return (false, false);
    }
}
