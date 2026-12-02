using CupriFace.Diagnostics;
using Xunit;

namespace CupriFace.Tests;

/// <summary>
/// CF0079: a :hover or :focus rule that changes a box's size, so pointing at one control moves the
/// ones around it. Every other check reads one layout and both of these layouts are fine — the
/// defect is the difference between them, so each test that must report has a twin that must not,
/// differing only in HOW the state is drawn.
/// </summary>
public class StateShiftTests
{
    private const string Row = """
        <body><div class="row">
          <button class="btn">Save</button><button class="btn">Cancel</button><button class="btn">Delete</button>
        </div><p class="after">Below the buttons</p></body>
        """;

    private const string Base = """
        body { margin: 16px; background: #ffffff; color: #111111; }
        .row { display: flex; align-items: center; gap: 8px; }
        .btn { padding: 8px 14px; background: #e8e8e8; color: #111111; border: 1px solid #999999; }
        """;

    private static IReadOnlyList<Finding> Check(string css, string html = Row, string code = "CF0079") =>
        [.. CupriDoctor.Check(html, css, width: 800, height: 600).Findings.Where(f => f.Code == code)];

    // ---- what it is for -------------------------------------------------------------------------

    [Fact]
    public void A_hover_border_that_grows_the_button_is_reported()
    {
        var f = Assert.Single(Check(Base + ".btn:hover { border: 3px solid #5b3fd6; }"));
        Assert.Contains("Hovering", f.Message);
        Assert.Contains(".btn:hover", f.Message);          // names the rule that did it
        Assert.Contains("border", f.Message);
        Assert.Contains("outline", f.Fix);
        Assert.StartsWith("hovering", f.State);
        Assert.Equal(Severity.Warning, f.Severity);
    }

    [Fact]
    public void The_same_border_width_at_rest_is_silent()
    {
        // The standard correct technique: reserve the border, change only its colour.
        Assert.Empty(Check(Base.Replace("border: 1px solid #999999", "border: 3px solid transparent")
                           + ".btn:hover { border: 3px solid #5b3fd6; }"));
    }

    [Fact]
    public void Growing_with_a_transform_is_silent()
    {
        Assert.Empty(Check(Base + ".btn:hover { transform: scale(1.1); }"));
    }

    [Fact]
    public void A_colour_change_is_silent()
    {
        Assert.Empty(Check(Base + ".btn:hover { background: #d0d0ff; border-color: #5b3fd6; }"));
    }

    [Fact]
    public void Larger_type_on_hover_is_reported()
    {
        // The other classic: a larger or bolder face is wider, so the buttons after it move.
        // font-size rather than font-weight, because whether bold is wider depends on the
        // machine: the macOS runner's default face has no bold, the engine's synthetic bold does
        // not widen it, nothing moves — and the check is RIGHT to say nothing there.
        var f = Assert.Single(Check(Base + ".btn:hover { font-size: 22px; }"));
        Assert.Contains("font-size", f.Message);
        Assert.Contains("wider", f.Fix);
    }

    [Fact]
    public void A_transition_is_judged_where_it_arrives()
    {
        // The first frame after hovering has moved nothing; the layout it settles on has.
        Assert.Single(Check(Base + ".btn { transition: padding 0.2s; } .btn:hover { padding: 12px 20px; }"));
    }

    // Focus is reached by Tab, and Tab stops at controls: cupri-button rather than a bare <button>.
    private static readonly string Controls = Row.Replace("<button", "<cupri-button").Replace("</button>", "</cupri-button>");

    [Fact]
    public void A_focus_border_is_reported()
    {
        // CLAUDE.md "Five things" §2, checked rather than only written down.
        var f = Assert.Single(Check(Base + ".btn:focus { border: 3px solid #5b3fd6; }", Controls));
        Assert.Contains("Focusing", f.Message);
        Assert.Contains("\"Save\"", f.State);
    }

    [Fact]
    public void A_focus_outline_is_silent()
    {
        Assert.Empty(Check(Base + ".btn:focus { outline: 3px solid #5b3fd6; outline-offset: 2px; }", Controls));
    }

    [Fact]
    public void A_hovered_card_that_grows_inside_itself_is_silent()
    {
        // The hovered element may change however it likes inside its own box: here its body
        // reveals a line, inside a card whose height is fixed, so nothing outside moves.
        var html = """
            <body><div class="card"><div class="title">Card</div><div class="more">Details</div></div>
            <p class="after">Below</p></body>
            """;
        var css = "body{margin:16px} .card{height:80px;background:#eee;padding:8px;box-sizing:border-box}"
                  + " .more{display:none} .card:hover .more{display:block}";
        Assert.Empty(Check(css, html));
    }

    [Fact]
    public void One_finding_per_rule_not_per_button()
    {
        // Three buttons share the rule; the fix is one edit, so the report is one line.
        Assert.Single(Check(Base + ".btn:hover { padding: 12px 20px; }"));
    }

    [Fact]
    public void A_page_with_no_state_rules_costs_nothing_and_says_nothing()
    {
        Assert.Empty(Check(Base));
    }

    [Fact]
    public void A_looping_size_animation_elsewhere_is_not_blamed_on_the_hover()
    {
        // Something that moves with nobody touching it would read as a shift in every state.
        // 7s, not a divisor of the check's 30s clock steps: those would sample the same frame every
        // time and the test would pass with the guard removed (it did).
        var html = Row.Replace("<p class=\"after\">", "<div class=\"pulse\"></div><p class=\"after\">");
        var css = Base + ".btn:hover { background: #d0d0ff; }"
                  + " .pulse { height: 10px; background: #5b3fd6; animation: pulse 7s infinite; }"
                  + " @keyframes pulse { from { width: 20px; } to { width: 200px; } }";
        Assert.Empty(Check(css, html));
    }

    // ---- contrast, in the colours a hover paints --------------------------------------------------

    [Fact]
    public void Text_unreadable_only_while_hovered_is_reported_with_its_state()
    {
        var f = Assert.Single(Check(Base + ".btn:hover { background: #222222; }", code: "CF0090"));
        Assert.StartsWith("hovering", f.State);
    }

    [Fact]
    public void Readable_hover_colours_add_nothing()
    {
        Assert.Empty(Check(Base + ".btn:hover { background: #222222; color: #ffffff; }", code: "CF0090"));
    }
}
