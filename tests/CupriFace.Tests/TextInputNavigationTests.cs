using CupriFace.Diagnostics;
using CupriFace.Interaction;
using Xunit;

namespace CupriFace.Tests;

public class TextInputNavigationTests
{
    private sealed class Model
    {
        public string Value { get; set; } = "abc";
        public string Other { get; set; } = "";
        public bool Open { get; set; } = true;
        public double Number { get; set; } = 3;
    }

    private const string Html = """
        <body>
          <div class='up b' role='button'>Up</div>
          <div class='left b' role='button'>Left</div>
          <cupri-textfield class='field' value='{{Value}}'></cupri-textfield>
          <div class='right b' role='button'>Right</div>
          <div class='down b' role='button'>Down</div>
        </body>
        """;
    private const string Css = """
        body { margin:0; background:#fff; }
        .b { position:absolute; width:80px; height:40px; background:#234; color:#fff; }
        .up { left:140px; top:20px; }
        .left { left:20px; top:110px; }
        .field { position:absolute; left:120px; top:110px; width:120px; }
        .right { left:260px; top:110px; }
        .down { left:140px; top:200px; }
        """;

    private static TestDoc Open(bool enabled = true, string? html = null)
    {
        var t = new TestDoc(html ?? Html, Css, new Model(), width: 400, height: 300, components: true);
        t.Doc.ArrowKeyNavigation = NavigationMode.Spatial;
        if (enabled) t.Doc.TextInputNavigation = TextInputNavigationMode.NavigateAtBoundary;
        Assert.True(t.Doc.Focus("[data-bind-value='Value']"));
        t.Layout();
        return t;
    }

    private static void Press(TestDoc t, EditKey key, bool pad)
    {
        if (pad) { t.Doc.DispatchGamepadKey(key, true); t.Doc.DispatchGamepadKey(key, false); t.Layout(); }
        else { t.Key(key); t.Doc.DispatchKeyUp(key); }
    }

    [Theory]
    [InlineData(EditKey.Up)]
    [InlineData(EditKey.Down)]
    [InlineData(EditKey.Left)]
    [InlineData(EditKey.Right)]
    public void Default_keeps_arrows_in_the_editor(EditKey key)
    {
        using var t = Open(false);
        Assert.Equal(TextInputNavigationMode.Edit, t.Doc.TextInputNavigation);
        t.Doc.SetTextSelection(key == EditKey.Left ? 0 : 3, key == EditKey.Left ? 0 : 3);
        t.Key(key);
        Assert.True(t.Doc.GetTextInputState().Focused);
    }

    [Theory]
    [InlineData(EditKey.Up, "Up", false)]
    [InlineData(EditKey.Down, "Down", false)]
    [InlineData(EditKey.Left, "Left", false)]
    [InlineData(EditKey.Right, "Right", false)]
    [InlineData(EditKey.Up, "Up", true)]
    [InlineData(EditKey.Down, "Down", true)]
    [InlineData(EditKey.Left, "Left", true)]
    [InlineData(EditKey.Right, "Right", true)]
    public void Opt_in_leaves_the_field_in_the_requested_direction(EditKey key, string target, bool pad)
    {
        using var t = Open();
        if (key == EditKey.Left) t.Doc.SetTextSelection(0, 0);
        Press(t, key, pad);
        Assert.False(t.Doc.GetTextInputState().Focused);
        Assert.Equal(target, t.FocusedName());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Editing_selection_and_modified_keys_stay_in_the_field(bool pad)
    {
        using var t = Open();
        t.Doc.SetTextSelection(2, 2);
        Press(t, EditKey.Left, pad);
        Assert.Equal(1, t.Doc.GetTextInputState().SelStart);
        Press(t, EditKey.Right, pad);
        Assert.Equal(2, t.Doc.GetTextInputState().SelStart);
        t.Key(EditKey.SelectAll);
        Press(t, EditKey.Left, pad);
        Assert.True(t.Doc.GetTextInputState().Focused);
        Assert.Equal(0, t.Doc.GetTextInputState().SelStart);
        t.Key(EditKey.Right, KeyMods.Shift);
        Assert.Equal(1, t.Doc.GetTextInputState().SelEnd);
        t.Key(EditKey.Up, KeyMods.Shift);
        t.Key(EditKey.Down, KeyMods.Ctrl);
        Assert.True(t.Doc.GetTextInputState().Focused);
        t.Key(EditKey.Backspace);
        Assert.Equal("bc", t.Doc.GetTextInputState().Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Empty_and_password_fields_can_be_left(bool password)
    {
        using var t = Open(html: password ? Html.Replace("cupri-textfield", "cupri-password") : Html);
        t.Doc.SetTextSelection(0, 3);
        t.Key(EditKey.Backspace);
        Assert.Equal("", t.Doc.GetTextInputState().Value);
        Assert.Equal(password, t.Doc.GetTextInputState().Masked);
        t.Key(EditKey.Right);
        Assert.Equal("Right", t.FocusedName());
    }

    [Fact]
    public void Composition_commits_without_leaving_on_the_same_key()
    {
        using var t = Open();
        t.Doc.SetComposition("test");
        t.Key(EditKey.Down);
        Assert.True(t.Doc.GetTextInputState().Focused);
        Assert.False(t.Doc.HasComposition);
        t.Key(EditKey.Down);
        Assert.Equal("Down", t.FocusedName());
    }

    [Theory]
    [InlineData("<cupri-textarea value='{{Value}}'></cupri-textarea>")]
    [InlineData("<cupri-number value='{{Number}}'></cupri-number>")]
    public void Multiline_and_numeric_editors_keep_their_keys(string editor)
    {
        using var t = new TestDoc("<body>" + editor + "<cupri-button>Next</cupri-button></body>",
            model: new Model(), components: true);
        t.Doc.TextInputNavigation = TextInputNavigationMode.NavigateAtBoundary;
        t.ClickNode(t.Find(n => n.Element?.HasAttribute("data-bind-value") == true)!);
        var input = t.Doc.GetTextInputState();
        Assert.True(input.Multiline || input.Numeric);
        t.Key(EditKey.Down);
        t.Key(EditKey.Right);
        Assert.True(t.Doc.GetTextInputState().Focused);
    }

    [Fact]
    public void Combobox_suggestions_keep_up_down_and_enter()
    {
        var model = new Model { Value = "" };
        using var t = new TestDoc("""
            <body><cupri-combobox value='{{Value}}'><cupri-option value='First'>First</cupri-option>
            <cupri-option value='Second'>Second</cupri-option></cupri-combobox><cupri-button>Next</cupri-button></body>
            """, model: model, components: true);
        t.Doc.TextInputNavigation = TextInputNavigationMode.NavigateAtBoundary;
        t.ClickNode(t.FindRole("textbox"));
        t.Key(EditKey.Down);
        Assert.True(t.Doc.GetTextInputState().Focused);
        t.Key(EditKey.Down);
        t.Key(EditKey.Enter);
        Assert.Equal("Second", model.Value);
    }

    [Theory]
    [InlineData(InputRoute.Consume, true)]
    [InlineData(InputRoute.Ignore, false)]
    public void Keyboard_routing_is_respected_at_the_boundary(InputRoute route, bool handled)
    {
        using var t = Open();
        t.Doc.KeyboardNavigation = route;
        Assert.Equal(handled, t.Doc.DispatchKey(null, EditKey.Down));
        Assert.True(t.Doc.GetTextInputState().Focused);
        t.Doc.DispatchGamepadKey(EditKey.Down, true);
        Assert.Equal("Down", t.FocusedName());
    }

    [Fact]
    public void Disabled_keyboard_arrows_do_not_move_but_pad_still_does()
    {
        using var t = Open();
        t.Doc.ArrowKeyNavigation = NavigationMode.Disabled;
        t.Key(EditKey.Down);
        Assert.True(t.Doc.GetTextInputState().Focused);
        Press(t, EditKey.Down, true);
        Assert.Equal("Down", t.FocusedName());
    }

    [Fact]
    public void Sequential_mode_uses_document_order()
    {
        using var t = Open();
        t.Doc.ArrowKeyNavigation = NavigationMode.Sequential;
        t.Key(EditKey.Down);
        Assert.Equal("Right", t.FocusedName());
    }

    [Fact]
    public void Registered_vertical_shortcut_runs_before_the_policy()
    {
        using var t = Open();
        var calls = 0;
        t.Doc.OnShortcut(KeyMods.None, "Down", () => calls++);
        t.Key(EditKey.Down);
        Assert.Equal(1, calls);
        Assert.True(t.Doc.GetTextInputState().Focused);
    }

    [Theory]
    [InlineData(NavigationMode.Sequential)]
    [InlineData(NavigationMode.Spatial)]
    public void Horizontal_boundary_without_a_target_does_not_wrap(NavigationMode mode)
    {
        using var t = new TestDoc("""
            <body><cupri-button>Before</cupri-button><cupri-textfield value='{{Value}}'></cupri-textfield></body>
            """, model: new Model(), components: true);
        t.Doc.TextInputNavigation = TextInputNavigationMode.NavigateAtBoundary;
        t.Doc.ArrowKeyNavigation = mode;
        t.Doc.Focus("[data-bind-value='Value']");
        t.Key(EditKey.Right);
        Assert.True(t.Doc.GetTextInputState().Focused);
    }

    [Fact]
    public void First_arrow_in_a_new_dialog_starts_from_the_explicitly_focused_field()
    {
        using var t = new TestDoc("""
            <body><cupri-dialog open='{{Open}}'><cupri-textfield value='{{Value}}'></cupri-textfield>
            <cupri-password value='{{Other}}'></cupri-password><cupri-button>Save</cupri-button></cupri-dialog></body>
            """, ".cupri-textfield,.cupri-pw { display:block; margin-bottom:16px; }",
            new Model(), components: true);
        t.Doc.TextInputNavigation = TextInputNavigationMode.NavigateAtBoundary;
        t.Doc.ArrowKeyNavigation = NavigationMode.Spatial;
        Assert.True(t.Doc.Focus("[data-bind-value='Other']"));
        t.Key(EditKey.Down);
        Assert.Equal("Save", t.FocusedName());
    }

    [Theory]
    [InlineData(360, 800)]
    [InlineData(1280, 800)]
    public void Off_centre_actions_use_scoped_tab_fallback(int width, int height)
    {
        using var t = new TestDoc("""
            <body><cupri-button class='outside'>Outside</cupri-button><cupri-dialog open='{{Open}}'>
              <cupri-textfield class='wide' value='{{Value}}'></cupri-textfield>
              <cupri-password class='wide' value='{{Other}}'></cupri-password>
              <div class='actions'><cupri-button>Cancel</cupri-button><cupri-button>Save</cupri-button></div>
            </cupri-dialog></body>
            """, """
            body { margin:0; background:#fff; }
            .outside { margin:16px; }
            .cupri-dialog-panel { width:calc(100% - 48px); max-width:560px; }
            .wide { display:block; width:100%; margin-bottom:16px; }
            .actions { display:flex; gap:12px; }
            """, new Model(), width: width, height: height, components: true);
        t.Doc.TextInputNavigation = TextInputNavigationMode.NavigateAtBoundary;
        t.Doc.ArrowKeyNavigation = NavigationMode.Spatial;
        Assert.True(t.Doc.Focus("[data-bind-value='Value']"));
        t.Type("x");
        t.Key(EditKey.Down);
        Assert.True(t.Doc.GetTextInputState().Masked);
        t.Key(EditKey.Down);
        Assert.False(t.Doc.GetTextInputState().Focused);
        Assert.Contains(t.FocusedName(), new[] { "Cancel", "Save" });
        var report = CupriDoctor.Check(t.Doc);
        Assert.True(report.IsClean, report.ToString());
        Directory.CreateDirectory("artifacts");
        using var image = t.Doc.RenderToImage(width, height);
        using var data = image.Encode(SkiaSharp.SKEncodedImageFormat.Png, 90);
        using var output = File.Create($"artifacts/input-navigation-{width}.png");
        data.SaveTo(output);
    }
}
