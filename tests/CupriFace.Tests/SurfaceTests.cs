using CupriFace.Paint;
using SkiaSharp;
using Xunit;

namespace CupriFace.Tests;

/// <summary>
/// The live-surface seam (<c>data-cupri-surface</c> + <see cref="SurfaceRegistry"/>): the generic
/// "element whose pixels come from an external producer" lane that video rides (and later 3D).
/// </summary>
public class SurfaceTests
{
    private sealed class FakeSurface : ISurfaceSource
    {
        public SKImage? CurrentFrame { get; set; }
        public (int W, int H)? NaturalSize { get; set; }
        public bool Ticking { get; set; }
    }

    private static SKImage Solid(int w, int h, SKColor color)
    {
        using var surface = SKSurface.Create(new SKImageInfo(w, h));
        surface.Canvas.Clear(color);
        return surface.Snapshot();
    }

    private static int CountApprox(byte[] rgba, byte r, byte g, byte b)
    {
        var n = 0;
        for (var i = 0; i + 3 < rgba.Length; i += 4)
            if (Math.Abs(rgba[i] - r) < 8 && Math.Abs(rgba[i + 1] - g) < 8 && Math.Abs(rgba[i + 2] - b) < 8)
                n++;
        return n;
    }

    private const string Html = "<body><div class='v' data-cupri-surface='s'></div></body>";
    private const string Css = ".v { width: 100px; height: 60px; }";

    [Fact]
    public void Frames_paint_and_a_swap_repaints_the_new_frame()
    {
        using var t = new TestDoc(Html, Css);
        var s = new FakeSurface { CurrentFrame = Solid(100, 60, new SKColor(200, 30, 30)) };
        t.Doc.Surfaces.Register("s", s);

        var px1 = t.Doc.RenderToPixels(200, 120);
        Assert.True(CountApprox(px1, 200, 30, 30) > 4000, "the first frame must paint");

        s.CurrentFrame = Solid(100, 60, new SKColor(30, 30, 200));
        t.Doc.Surfaces.NotifyFrame();
        var px2 = t.Doc.RenderToPixels(200, 120);
        Assert.True(CountApprox(px2, 30, 30, 200) > 4000, "the swapped frame must paint");
        Assert.Equal(0, CountApprox(px2, 200, 30, 30));
    }

    [Fact]
    public void Poster_shows_until_the_first_frame_then_the_frame_wins()
    {
        // Poster = data: URI (the ImageSrc lane); the surface exists but has no frame yet.
        using var poster = Solid(100, 60, new SKColor(30, 160, 30));
        using var data = poster.Encode(SKEncodedImageFormat.Png, 100);
        var html = $"<body><div class='v' data-cupri-surface='s' " +
                   $"data-cupri-image='data:image/png;base64,{Convert.ToBase64String(data.ToArray())}'></div></body>";

        using var t = new TestDoc(html, Css);
        var s = new FakeSurface();
        t.Doc.Surfaces.Register("s", s);

        Assert.True(CountApprox(t.Doc.RenderToPixels(200, 120), 30, 160, 30) > 4000, "poster paints before the first frame");

        s.CurrentFrame = Solid(100, 60, new SKColor(30, 30, 200));
        t.Doc.Surfaces.NotifyFrame();
        var px = t.Doc.RenderToPixels(200, 120);
        Assert.True(CountApprox(px, 30, 30, 200) > 4000, "the live frame replaces the poster");
        Assert.Equal(0, CountApprox(px, 30, 160, 30));
    }

    [Fact]
    public void Surface_mipmaps_are_on_by_default_and_can_be_turned_off()
    {
        // One-pixel stripes shown at an eighth of their size: the case mipmaps exist for. Through
        // them the stripes average to grey; without them the sampler lands between whichever
        // stripes it lands between.
        using var surface = SKSurface.Create(new SKImageInfo(400, 400));
        surface.Canvas.Clear(SKColors.White);
        using (var black = new SKPaint { Color = SKColors.Black })
            for (var x = 0; x < 400; x += 2) surface.Canvas.DrawRect(x, 0, 1, 400, black);
        using var stripes = surface.Snapshot();

        using var t = new TestDoc(Html, ".v { width: 50px; height: 50px; }");
        t.Doc.Surfaces.Register("s", new FakeSurface { CurrentFrame = stripes });

        Assert.True(t.Doc.SurfaceMipmaps);
        var smooth = t.Doc.RenderToPixels(200, 120);

        Assert.True(t.Doc.BuildDisplayList(200, 120).SurfaceMipmaps);

        // What is asserted is that the choice reaches the frame, not what the pixels come out as:
        // whether plain linear sampling of these stripes differs from the mip chain depends on the
        // Skia build (it does on x64, and on the arm64 macOS runner both average to the same grey).
        t.Doc.SurfaceMipmaps = false;
        Assert.False(t.Doc.BuildDisplayList(200, 120).SurfaceMipmaps);
        _ = t.Doc.RenderToPixels(200, 120);      // and the frame drawn that way does not throw

        t.Doc.SurfaceMipmaps = true;
        Assert.True(t.Doc.BuildDisplayList(200, 120).SurfaceMipmaps);
        Assert.Equal(smooth, t.Doc.RenderToPixels(200, 120));
    }

    [Fact]
    public void Natural_size_drives_layout_like_an_image()
    {
        using var t = new TestDoc("<body><div data-cupri-surface='s'></div></body>");   // no CSS size
        t.Doc.Surfaces.Register("s", new FakeSurface { NaturalSize = (200, 100) });
        t.Layout();

        var node = t.Find(n => n.SurfaceKey == "s")!;
        Assert.Equal(200, node.Width, 1);
        Assert.Equal(100, node.Height, 1);
    }

    [Fact]
    public void A_ticking_surface_keeps_the_render_loop_live()
    {
        using var t = new TestDoc(Html, Css);
        var s = new FakeSurface();
        t.Doc.Surfaces.Register("s", s);
        Assert.False(t.Doc.HasActiveAnimations);

        s.Ticking = true;                            // "playing"
        Assert.True(t.Doc.HasActiveAnimations);      // hosts keep painting, like a CSS animation

        s.Ticking = false;                           // "paused"
        Assert.False(t.Doc.HasActiveAnimations);     // idle window costs nothing again
    }

    private sealed class UnderlaySurface : ISurfaceSource
    {
        public SKImage? CurrentFrame => null;
        public (int W, int H)? NaturalSize => (100, 60);
        public bool Ticking => false;
        public bool Ready;                       // flips true when the host's element can show
        public bool HostComposited => Ready;
    }

    private sealed class HostSurface : IHostCompositedSurfaceSource
    {
        public SKImage? CurrentFrame => null;
        public (int W, int H)? NaturalSize => (100, 60);
        public bool Ticking => false;
        public bool HostComposited => true;
        public int Attached { get; private set; }
        public int Arranged { get; private set; }
        public int Detached { get; private set; }
        public void Attach(IHostSurfaceContext context) => Attached++;
        public void Arrange(HostSurfacePlacement placement) => Arranged++;
        public void Detach() => Detached++;
    }

    [Theory]
    [InlineData(1f, 1f, 1f)]
    [InlineData(1.5f, 2f, 3f)]
    [InlineData(2f, 0.5f, 1f)]
    public void Native_surface_scale_composes_host_and_page_zoom(float hostScale, float pageZoom, float expected) =>
        Assert.Equal(expected, HostSurfaceGeometry.ComposePhysicalScale(hostScale, pageZoom), 3);

    [Fact]
    public void Fixed_fullscreen_surface_escapes_document_ancestor_clipping()
    {
        using var t = new TestDoc("""
            <body><div class='content'><div class='video'></div></div></body>
            """, """
            .content { position:absolute; left:224px; top:0; width:1696px; height:1080px; overflow:hidden; }
            .video { position:fixed; left:0; top:0; width:1920px; height:1080px; }
            """, width: 1920, height: 1080);
        var video = t.Find(n => n.Element?.ClassList.Contains("video") == true)!;
        var (x, y, width, height) = CupriFace.Interaction.HitTesting.ScreenBox(video);

        var visible = HostSurfaceGeometry.VisibleBounds(video, x, y, width, height);

        Assert.Equal((0f, 0f, 1920f, 1080f), visible);
    }

    [Fact]
    public void Ordinary_surface_still_honours_document_ancestor_clipping()
    {
        using var t = new TestDoc("""
            <body><div class='content'><div class='video'></div></div></body>
            """, """
            .content { position:absolute; left:224px; top:0; width:1696px; height:1080px; overflow:hidden; }
            .video { position:absolute; left:-224px; top:0; width:1920px; height:1080px; }
            """, width: 1920, height: 1080);
        var video = t.Find(n => n.Element?.ClassList.Contains("video") == true)!;
        var (x, y, width, height) = CupriFace.Interaction.HitTesting.ScreenBox(video);

        var visible = HostSurfaceGeometry.VisibleBounds(video, x, y, width, height);

        Assert.Equal((224f, 0f, 1920f, 1080f), visible);
    }

    [Fact]
    public void Contained_host_surface_is_fitted_and_centred_before_reaching_the_native_adapter()
    {
        var placement = new HostSurfacePlacement(
            0, 0, 1920, 1036,
            0, 0, 0, 0,
            true, "contain", HostSurfaceTransform.Identity, 1);

        var fitted = HostSurfaceGeometry.ApplyObjectFit(placement, (3840, 2160));

        Assert.Equal(39.11f, fitted.X, 2);
        Assert.Equal(0f, fitted.Y, 2);
        Assert.Equal(1841.78f, fitted.Width, 2);
        Assert.Equal(1036f, fitted.Height, 2);
    }

    [Fact]
    public void Contained_host_surface_moves_clips_and_occluders_into_the_fitted_window()
    {
        var placement = new HostSurfacePlacement(
            100, 200, 400, 300,
            30, 20, 40, 10,
            true, "contain", HostSurfaceTransform.Identity, 1,
            [new HostSurfaceOcclusion(120, 80, 50, 60)]);

        var fitted = HostSurfaceGeometry.ApplyObjectFit(placement, (1600, 900));

        Assert.Equal(100f, fitted.X, 2);
        Assert.Equal(237.5f, fitted.Y, 2);
        Assert.Equal(400f, fitted.Width, 2);
        Assert.Equal(225f, fitted.Height, 2);
        Assert.Equal(0f, fitted.ClipTop, 2);
        Assert.Equal(2.5f, fitted.ClipBottom, 2);
        Assert.Equal(42.5f, Assert.Single(fitted.Occlusions!).Y, 2);
    }

    [Fact]
    public void A_popup_over_a_host_composited_surface_makes_it_stand_down()
    {
        // The menu is painted by the engine and the surface is composited on top of the engine, so
        // one of the two has to give. It is the surface: an invisible menu is never the right answer.
        using var t = new TestDoc("""
            <body><div class='pic' style='width:320px;height:180px'></div>
            <div class='menu' data-surface-occluder></div></body>
            """, ".menu { position:fixed; left:40px; top:60px; width:150px; height:90px; }");
        t.Layout();
        var pic = t.Find(n => n.Element?.ClassList.Contains("pic") == true)!;

        Assert.True(HostSurfaceGeometry.IsOccluded(t.Doc.Root, 0, 0, 320, 180));
        Assert.NotNull(pic);
    }

    [Fact]
    public void A_popup_beside_a_host_composited_surface_costs_it_nothing()
    {
        using var t = new TestDoc("""
            <body><div class='pic' style='width:320px;height:180px'></div>
            <div class='menu' data-surface-occluder></div></body>
            """, ".menu { position:fixed; left:400px; top:60px; width:150px; height:90px; }");
        t.Layout();

        Assert.False(HostSurfaceGeometry.IsOccluded(t.Doc.Root, 0, 0, 320, 180));
    }

    [Fact]
    public void A_closed_popup_is_not_an_occluder()
    {
        // display:none lays out with no area, which is why the marker can live on the control for
        // good rather than being toggled as it opens and closes.
        using var t = new TestDoc("""
            <body><div class='pic' style='width:320px;height:180px'></div>
            <div class='menu' data-surface-occluder></div></body>
            """, ".menu { position:fixed; display:none; left:40px; top:60px; width:150px; height:90px; }");
        t.Layout();

        Assert.False(HostSurfaceGeometry.IsOccluded(t.Doc.Root, 0, 0, 320, 180));
    }

    [Fact]
    public void Overlay_chrome_shortens_a_host_composited_surface_by_its_measured_height()
    {
        // A host-composited surface is presented OVER everything the engine paints, so engine
        // chrome inside the element has to be excluded from the box the host is given.
        using var t = new TestDoc("""
            <body><div class='pic' style='width:320px;height:180px;position:relative'>
              <div class='bar' data-surface-overlay></div>
            </div></body>
            """, ".bar { position:absolute; left:0; right:0; bottom:0; height:44px; }");
        t.Layout();
        var pic = t.Find(n => n.Element?.ClassList.Contains("pic") == true)!;

        Assert.Equal(44f, HostSurfaceGeometry.OverlayBottomInset(pic, 0, 180), 1);
    }

    [Fact]
    public void Overlay_inset_follows_the_stylesheet_rather_than_a_constant()
    {
        // The whole point of measuring: restyle the bar and the native surface moves with it.
        using var t = new TestDoc("""
            <body><div class='pic' style='width:320px;height:180px;position:relative'>
              <div class='bar' data-surface-overlay></div>
            </div></body>
            """, ".bar { position:absolute; left:0; right:0; bottom:0; height:72px; }");
        t.Layout();
        var pic = t.Find(n => n.Element?.ClassList.Contains("pic") == true)!;

        Assert.Equal(72f, HostSurfaceGeometry.OverlayBottomInset(pic, 0, 180), 1);
    }

    [Fact]
    public void Overlay_chrome_that_is_not_on_the_bottom_edge_is_overdrawn_rather_than_guessed_at()
    {
        // Shortening the box cannot resolve a floating overlay, so it must not pretend to.
        using var t = new TestDoc("""
            <body><div class='pic' style='width:320px;height:180px;position:relative'>
              <div class='bar' data-surface-overlay></div>
            </div></body>
            """, ".bar { position:absolute; left:0; right:0; top:20px; height:44px; }");
        t.Layout();
        var pic = t.Find(n => n.Element?.ClassList.Contains("pic") == true)!;

        Assert.Equal(0f, HostSurfaceGeometry.OverlayBottomInset(pic, 0, 180), 1);
    }

    [Fact]
    public void A_video_marks_its_control_bar_as_overlay_chrome_only_when_it_has_one()
    {
        using var withBar = new TestDoc(
            "<body><cupri-video src='c.webm' controls style='width:320px;height:180px'></cupri-video></body>",
            "", components: true);
        withBar.Layout();
        var bar = withBar.Find(n => n.Element?.ClassList.Contains("cupri-video-bar") == true
            && n.Element.HasAttribute("data-surface-overlay"));
        Assert.NotNull(bar);

        // controls="false" is absent-by-Flag, so there is no bar AND nothing to inset for — the
        // two have to agree, or the surface is shortened for chrome that was never rendered.
        using var off = new TestDoc(
            "<body><cupri-video src='c.webm' controls='false' style='width:320px;height:180px'></cupri-video></body>",
            "", components: true);
        off.Layout();
        Assert.Null(off.Find(n => n.Element?.ClassList.Contains("cupri-video-bar") == true));
        var video = off.Find(n => n.Element?.HasAttribute("data-cupri-video") == true)!;
        Assert.Equal(0f, HostSurfaceGeometry.OverlayBottomInset(video, 0, 180), 1);
    }

    [Fact]
    public void Fullscreen_control_bar_punches_an_overlay_without_resizing_the_video_surface()
    {
        using var t = new TestDoc(
            "<body><cupri-video src='c.webm' controls style='width:320px;height:180px'></cupri-video></body>",
            "", components: true, width: 800, height: 500);
        t.ClickMatch(n => n.Element?.GetAttribute("data-video-role") == "fullscreen");
        t.Layout();

        var video = t.Find(n => n.Element?.HasAttribute("data-cupri-video") == true)!;
        var bar = t.Find(n => n.Element?.ClassList.Contains("cupri-video-bar") == true)!;
        Assert.False(bar.Element!.HasAttribute("data-surface-overlay"));
        Assert.True(bar.Element.HasAttribute("data-surface-occluder"));
        Assert.Equal(0f, HostSurfaceGeometry.OverlayBottomInset(video, 0, 500), 1);

        var holes = HostSurfaceGeometry.GetOcclusions(t.Doc.Root, 0, 0, 800, 500);
        var hole = Assert.Single(holes);
        Assert.Equal(800f, hole.Width, 1);
        Assert.Equal(500f, hole.Y + hole.Height, 1);
    }

    [Fact]
    public void Host_composited_surface_contract_is_independent_of_platform_handles()
    {
        var surface = new HostSurface();
        Assert.IsAssignableFrom<ISurfaceSource>(surface);
        Assert.True(surface.HostComposited);
        Assert.DoesNotContain(typeof(IHostCompositedSurfaceSource).GetMethods(),
            method => method.GetParameters().Any(parameter => parameter.ParameterType == typeof(nint)));
    }

    [Fact]
    public void A_host_composited_surface_punches_a_transparent_hole_and_suppresses_the_poster()
    {
        using var poster = Solid(100, 60, new SKColor(30, 160, 30));
        using var data = poster.Encode(SKEncodedImageFormat.Png, 100);
        var html = $"<body><div class='v' data-cupri-surface='s' " +
                   $"data-cupri-image='data:image/png;base64,{Convert.ToBase64String(data.ToArray())}'></div></body>";

        using var t = new TestDoc(html, Css);
        var s = new UnderlaySurface();
        t.Doc.Surfaces.Register("s", s);

        // Not ready yet: the poster paints (the underlay can't show anything).
        Assert.True(CountApprox(t.Doc.RenderToPixels(200, 120), 30, 160, 30) > 4000);

        // Ready: the element becomes a transparent hole — poster suppressed, alpha 0 inside,
        // page background intact outside.
        s.Ready = true;
        t.Doc.Surfaces.NotifyFrame();
        var px = t.Doc.RenderToPixels(200, 120);   // clear defaults to transparent
        Assert.Equal(0, CountApprox(px, 30, 160, 30));
        var holeAlpha = px[(10 * 200 + 10) * 4 + 3];      // inside the 100x60 box
        var outsideAlpha = px[(110 * 200 + 150) * 4 + 3]; // below/right of it
        Assert.Equal(0, holeAlpha);
        Assert.Equal(0, outsideAlpha);                    // transparent doc background stays transparent
    }

    [Fact]
    public void Frame_arrival_wakes_an_idle_host_exactly_once()
    {
        using var t = new TestDoc(Html, Css);
        t.Doc.ConsumeImageArrived();                 // drain the initial state

        Assert.False(t.Doc.ConsumeImageArrived());
        t.Doc.Surfaces.NotifyFrame();                // paused seek / first frame while idle
        Assert.True(t.Doc.ConsumeImageArrived());    // one repaint…
        Assert.False(t.Doc.ConsumeImageArrived());   // …not a busy loop

        t.Doc.Surfaces.Register("s2", new FakeSurface());
        Assert.True(t.Doc.ConsumeImageArrived());    // registration repaints too (shows first state)
    }

    [Fact]
    public void ScreenTransform_matches_the_paint_paths_matrix()
    {
        // The web underlay follows this matrix; the painted hole follows the rasteriser's. They
        // must be the SAME mapping — centre = the transformed node's own box centre, transforms
        // composed outermost-first. Box (20,20,100,60), centre (70,50), translateX(10) scale(2):
        // origin (20,20) → (70+10 + 2·(20−70), 50 + 2·(20−50)) = (−20, −10).
        using var t = new TestDoc(
            "<body style='margin:0'><div style='margin:20px; width:100px; height:60px; " +
            "transform: translateX(10px) scale(2)' data-cupri-surface='probe'></div></body>",
            "", components: true, width: 400, height: 300);
        t.Layout();

        var node = t.Find(n => n.Element?.GetAttribute("data-cupri-surface") == "probe")!;
        var m = CupriFace.Interaction.HitTesting.ScreenTransform(node);
        Assert.False(m.IsIdentity);
        Assert.Equal(2, m.ScaleX, 3);
        Assert.Equal(2, m.ScaleY, 3);
        Assert.Equal(0, m.SkewX, 3);
        var mapped = m.MapPoint(20, 20);
        Assert.Equal(-20, mapped.X, 1);
        Assert.Equal(-10, mapped.Y, 1);

        // An untransformed node reports identity — hosts then skip the CSS transform entirely.
        using var plain = new TestDoc("<body><div data-cupri-surface='p2' style='width:50px;height:20px'></div></body>",
            "", components: true);
        plain.Layout();
        Assert.True(CupriFace.Interaction.HitTesting.ScreenTransform(
            plain.Find(n => n.Element?.GetAttribute("data-cupri-surface") == "p2")!).IsIdentity);
    }
}
