using CupriFace.Components;
using CupriFace.Diagnostics;
using CupriFace.Dom;
using CupriFace.Interaction;
using Xunit;

namespace CupriFace.Tests;

/// <summary>
/// What the Tab key stops on, and the doctor's CF0042 for a button nothing answers.
///
/// A bare <c>&lt;button&gt;</c> is a Tab stop once something is wired to it, and not before — a
/// control nothing answers is not one the keyboard should land on. <c>tabindex</c> is the author's
/// way to say otherwise, and was ignored: <c>tabindex="0"</c> did not make a Tab stop and
/// <c>tabindex="-1"</c> did not remove one.
/// </summary>
public class TabStopAndDeadButtonTests
{
    private static CupriDocument Load(string html, Action<CupriDocument>? configure = null)
    {
        var doc = CupriDocument.Load(html, "body{margin:0} button,div{padding:6px}");
        doc.UseComponents(ComponentRegistry.Default());
        configure?.Invoke(doc);
        doc.Refresh();
        using (doc.RenderToImage(600, 400)) { }
        return doc;
    }

    /// <summary>The label of each control Tab lands on, in order, until it comes back round.</summary>
    private static List<string> TabOrder(CupriDocument doc)
    {
        var order = new List<string>();
        for (var i = 0; i < 10; i++)
        {
            doc.DispatchKey(null, EditKey.Tab);
            using (doc.RenderToImage(600, 400)) { }
            var focused = Focused(doc.Root);
            if (focused is null) break;
            var label = Text(focused);
            if (order.Contains(label)) break;
            order.Add(label);
        }
        return order;

        static RenderNode? Focused(RenderNode n)
        {
            if (n.Element?.HasAttribute("data-focus") == true) return n;
            foreach (var c in n.Children) if (Focused(c) is { } f) return f;
            return null;
        }
        static string Text(RenderNode n) =>
            n.IsText ? (n.Text ?? "").Trim() : string.Concat(n.Children.Select(Text));
    }

    // ---- tab stops ----------------------------------------------------------------------------

    [Fact]
    public void A_button_something_answers_is_a_tab_stop()
    {
        using var doc = Load("<button class='save'>Save</button><button class='idle'>Idle</button>",
                             d => d.OnClick(".save", _ => { }));
        Assert.Equal(["Save"], TabOrder(doc));
    }

    [Fact]
    public void Tabindex_zero_makes_any_element_a_tab_stop()
    {
        using var doc = Load("<div class='a' tabindex='0'>First</div><button class='idle'>Idle</button>"
                             + "<div class='b' tabindex='0'>Second</div>");
        Assert.Equal(["First", "Second"], TabOrder(doc));
    }

    [Fact]
    public void Tabindex_minus_one_takes_a_wired_button_out_of_the_tab_order()
    {
        using var doc = Load("<button class='save'>Save</button><button class='skip' tabindex='-1'>Skip</button>",
                             d => { d.OnClick(".save", _ => { }); d.OnClick(".skip", _ => { }); });
        Assert.Equal(["Save"], TabOrder(doc));
    }

    [Fact]
    public void Tabindex_minus_one_still_answers_a_click()
    {
        // Out of the Tab order is not out of reach: the pointer still works, as on the web.
        var clicked = false;
        using var doc = Load("<button class='skip' tabindex='-1'>Skip</button>",
                             d => d.OnClick(".skip", _ => clicked = true));
        var box = HitTesting.AbsoluteBox(doc.Root.Children[0]);
        doc.DispatchClick(box.X + box.W / 2, box.Y + box.H / 2);
        Assert.True(clicked);
    }

    // ---- CF0042 ----------------------------------------------------------------------------------

    private static IReadOnlyList<Finding> Doctor(string html, Action<CupriDocument>? configure) =>
        [.. CupriDoctor.Check(html, "body{margin:0}", configure: configure).Findings.Where(f => f.Code == "CF0042")];

    [Fact]
    public void A_button_nothing_answers_is_reported()
    {
        var f = Assert.Single(Doctor("<button class='save'>Save</button><button class='cancel'>Cancel</button>",
                                     d => d.OnClick(".save", _ => { })));
        Assert.Contains("Cancel", f.Message);
        Assert.Contains("doc.OnClick(\".cancel\"", f.Fix);
    }

    [Fact]
    public void A_renamed_class_is_the_usual_cause()
    {
        // The C# says .delete, the markup was changed to .remove: the button is inert.
        Assert.Single(Doctor("<button class='remove'>Remove</button>", d => d.OnClick(".delete", _ => { })));
    }

    [Fact]
    public void Markup_without_its_app_says_nothing()
    {
        // No wiring at all is not evidence of a dead button — it is the doctor looking at markup
        // alone, where EVERY button would look dead.
        Assert.Empty(Doctor("<button class='save'>Save</button>", configure: null));
    }

    [Fact]
    public void A_handler_on_what_holds_it_counts()
    {
        // A click walks up until something takes it, so a toolbar's handler answers its buttons.
        Assert.Empty(Doctor("<div class='toolbar'><button>Bold</button><button>Italic</button></div>",
                            d => d.OnClick(".toolbar", _ => { })));
    }

    [Fact]
    public void A_built_in_hook_counts()
    {
        Assert.Empty(Doctor("<button class='save'>Save</button><button data-cupri-toggle>Menu</button>",
                            d => d.OnClick(".save", _ => { })));
    }

    [Fact]
    public void A_disabled_button_is_meant_to_do_nothing()
    {
        Assert.Empty(Doctor("<button class='save'>Save</button><button class='later' disabled>Later</button>",
                            d => d.OnClick(".save", _ => { })));
    }

    [Fact]
    public void A_role_button_div_is_a_button_too()
    {
        var f = Assert.Single(Doctor("<button class='save'>Save</button><div class='tile' role='button'>Open</div>",
                                     d => d.OnClick(".save", _ => { })));
        Assert.Contains("Open", f.Message);
    }

    [Fact]
    public void A_built_in_control_wires_itself()
    {
        Assert.Empty(Doctor("<button class='save'>Save</button><cupri-button>Native</cupri-button>",
                            d => d.OnClick(".save", _ => { })));
    }
}
