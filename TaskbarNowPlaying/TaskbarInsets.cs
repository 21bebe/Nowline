using System.Windows.Automation;

namespace Nowline;

/// <summary>
/// タスクバー上の「避けるべき場所」（右の通知領域・時計、左のウィジェット）の位置を UI Automation で調べる。
/// UI Automation は重いので、バックグラウンドで数秒おきに調べて結果をキャッシュする。
/// </summary>
internal sealed class TaskbarInsets
{
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(3);

    readonly object _gate = new();
    IntPtr _taskbar;
    int? _rightLimit;   // 通知領域・時計の左端（物理px）
    int? _leftLimit;    // ウィジェットボタンの右端（物理px）
    DateTime _lastRun = DateTime.MinValue;
    bool _running;

    /// <summary>キャッシュ済みの値を返し、古ければバックグラウンドで取り直す。</summary>
    public (int? RightLimit, int? LeftLimit, bool Known) Get(IntPtr taskbar)
    {
        lock (_gate)
        {
            bool stale = taskbar != _taskbar || DateTime.UtcNow - _lastRun > Interval;
            if (stale && !_running)
            {
                _running = true;
                if (taskbar != _taskbar)
                {
                    _rightLimit = null;
                    _leftLimit = null;
                    _lastRun = DateTime.MinValue;
                }
                _taskbar = taskbar;
                Task.Run(() => Scan(taskbar));
            }
            bool known = taskbar == _taskbar && _lastRun != DateTime.MinValue;
            return known ? (_rightLimit, _leftLimit, true) : (null, null, false);
        }
    }

    void Scan(IntPtr taskbar)
    {
        int? right = null, left = null;
        try
        {
            var root = AutomationElement.FromHandle(taskbar);
            var cond = new OrCondition(
                new PropertyCondition(AutomationElement.AutomationIdProperty, "SystemTrayIcon"),
                new PropertyCondition(AutomationElement.AutomationIdProperty, "WidgetsButton"),
                new PropertyCondition(AutomationElement.ClassNameProperty, "TrayNotifyWnd"));
            foreach (AutomationElement e in root.FindAll(TreeScope.Descendants, cond))
            {
                var r = e.Current.BoundingRectangle;
                if (r.IsEmpty || r.Width <= 0) continue;
                if (e.Current.AutomationId == "WidgetsButton")
                    left = Math.Max(left ?? int.MinValue, (int)r.Right);
                else
                    right = Math.Min(right ?? int.MaxValue, (int)r.Left);
            }
        }
        catch (Exception ex)
        {
            Log.Write("タスクバーの要素の取得に失敗", ex);
        }

        lock (_gate)
        {
            if (taskbar == _taskbar)
            {
                _rightLimit = right;
                _leftLimit = left;
            }
            _lastRun = DateTime.UtcNow;
            _running = false;
        }
    }
}
