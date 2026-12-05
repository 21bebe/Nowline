using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Nowline;

/// <summary>幅に収まらないときだけ横に流れるテキスト。</summary>
public sealed class MarqueeText : UserControl
{
    const double Gap = 40;          // 繰り返しの間隔
    const double Speed = 30;        // 論理px/秒
    static readonly TimeSpan Pause = TimeSpan.FromSeconds(2.5);

    readonly Canvas _canvas = new() { ClipToBounds = true };
    readonly StackPanel _panel = new() { Orientation = Orientation.Horizontal };
    readonly TextBlock _a = new();
    readonly TextBlock _b = new();
    readonly TranslateTransform _tt = new();
    string _text = "";

    public MarqueeText()
    {
        _b.Margin = new Thickness(Gap, 0, 0, 0);
        _panel.Children.Add(_a);
        _panel.Children.Add(_b);
        _panel.RenderTransform = _tt;
        _canvas.Children.Add(_panel);
        Content = _canvas;
        IsHitTestVisible = false;
        SizeChanged += (_, e) =>
        {
            if (e.WidthChanged) Restart();
        };
        Loaded += (_, _) => Restart();
    }

    public string Text
    {
        get => _text;
        set
        {
            value ??= "";
            if (_text == value) return;
            _text = value;
            _a.Text = value;
            _b.Text = value;
            Restart();
        }
    }

    /// <summary>文字を1行で全部出すのに必要な幅（論理px）。</summary>
    public double TextWidth
    {
        get
        {
            _a.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            return string.IsNullOrEmpty(_text) ? 0 : _a.DesiredSize.Width;
        }
    }

    void Restart()
    {
        _tt.BeginAnimation(TranslateTransform.XProperty, null);
        _tt.X = 0;

        _a.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var size = _a.DesiredSize;
        _canvas.Height = size.Height;

        if (ActualWidth <= 0 || size.Width <= ActualWidth)
        {
            _b.Visibility = Visibility.Collapsed;
            return;
        }

        _b.Visibility = Visibility.Visible;
        double distance = size.Width + Gap;
        var move = TimeSpan.FromSeconds(distance / Speed);
        var anim = new DoubleAnimationUsingKeyFrames { RepeatBehavior = RepeatBehavior.Forever };
        anim.KeyFrames.Add(new DiscreteDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(Pause)));
        anim.KeyFrames.Add(new LinearDoubleKeyFrame(-distance, KeyTime.FromTimeSpan(Pause + move)));
        Timeline.SetDesiredFrameRate(anim, 30); // CPU を食いすぎないように
        _tt.BeginAnimation(TranslateTransform.XProperty, anim);
    }
}
