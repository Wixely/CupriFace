using CupriFace.Interaction;
using CupriFace.Paint;
using CupriFace.Shell;
using SkiaSharp;
using Xunit;

namespace CupriFace.Tests;

public sealed class RenderFrameLifetimeTests
{
    [Fact]
    public void Fullscreen_posted_during_retained_render_defers_resize_and_keeps_both_canvases_alive()
    {
        using var doc = CupriDocument.Load("<body>Fullscreen</body>", "body{margin:0;background:#ffffff}");
        using var retained = new RetainedFrame();
        var lifetime = new RenderFrameLifetime();
        SKSurface? target = SKSurface.Create(new SKImageInfo(320, 200));
        int frames = 0, releases = 0;
        void Release()
        {
            target?.Dispose();
            target = null;
            releases++;
        }
        void Render(int width, int height)
        {
            if (!lifetime.TryBegin()) return;
            try
            {
                frames++;
                target ??= SKSurface.Create(new SKImageInfo(width, height));
                Assert.True(retained.Draw(doc, target.Canvas, null, width, height,
                    width, height, 1, SKColors.White));
                Assert.NotEqual(IntPtr.Zero, target.Handle);
                target.Canvas.Save();
                target.Canvas.Restore();
            }
            finally { lifetime.End(Release); }
        }

        doc.WindowCommandRequested += _ =>
        {
            lifetime.InvalidateSurface(Release);
            Render(640, 400);
            Assert.Equal(1, frames);
            Assert.Equal(0, releases);
            Assert.True(lifetime.SurfaceInvalidated);
        };
        doc.Post(() => doc.RequestWindowCommand(WindowCommand.EnterFullscreen));
        try
        {
            Render(320, 200);
            Assert.Null(target);
            Assert.Equal(1, releases);
            Assert.False(lifetime.IsRendering);

            Render(640, 400);
            Assert.Equal(2, frames);
            Assert.Equal(new SKRectI(0, 0, 640, 400), retained.LastDamage);
            using var image = target!.Snapshot();
            using var bitmap = SKBitmap.FromImage(image);
            Assert.Equal(SKColors.White, bitmap.GetPixel(630, 390));
        }
        finally { target?.Dispose(); }
    }

    [Fact]
    public void Multiple_resizes_release_once_and_exceptions_do_not_leave_rendering_locked()
    {
        var lifetime = new RenderFrameLifetime();
        int releases = 0;
        void Release() => releases++;
        Assert.Throws<InvalidOperationException>((Action)(() =>
        {
            Assert.True(lifetime.TryBegin());
            try
            {
                lifetime.InvalidateSurface(Release);
                lifetime.InvalidateSurface(Release);
                Assert.False(lifetime.TryBegin());
                Assert.Equal(0, releases);
                throw new InvalidOperationException("Frame failed");
            }
            finally { lifetime.End(Release); }
        }));
        Assert.Equal(1, releases);
        Assert.False(lifetime.SurfaceInvalidated);
        Assert.True(lifetime.TryBegin());
        lifetime.End(Release);
        Assert.Equal(1, releases);
    }

    [Fact]
    public void Resize_between_frames_releases_immediately_and_allows_live_resize_rendering()
    {
        var lifetime = new RenderFrameLifetime();
        int releases = 0;
        lifetime.InvalidateSurface(() => releases++);
        Assert.Equal(1, releases);
        Assert.True(lifetime.TryBegin());
        lifetime.End(() => releases++);
        Assert.Equal(1, releases);
    }
}
