using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace Nowline;

/// <summary>
/// ジャケット画像をぼかした背景画像を作る。
/// ぼかしは1回だけ計算して画像にしておく（毎フレームぼかすと重いため）。同じジャケットなら使い回す。
/// </summary>
internal static class ArtBlur
{
    static readonly ConditionalWeakTable<BitmapSource, BitmapSource> Cache = new();

    public static BitmapSource Make(BitmapSource art)
    {
        if (Cache.TryGetValue(art, out var cached)) return cached;

        const int size = 96;
        const double radius = 18;
        var host = new Grid { Width = size, Height = size, ClipToBounds = true };
        host.Children.Add(new Image
        {
            Source = art,
            Stretch = Stretch.UniformToFill,
            Margin = new Thickness(-radius), // 端が透明に滲まないように大きめに描く
            Effect = new BlurEffect { Radius = radius, KernelType = KernelType.Gaussian },
        });
        host.Measure(new Size(size, size));
        host.Arrange(new Rect(0, 0, size, size));
        var rtb = new RenderTargetBitmap(size, size, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(host);
        rtb.Freeze();
        Cache.AddOrUpdate(art, rtb);
        return rtb;
    }
}
