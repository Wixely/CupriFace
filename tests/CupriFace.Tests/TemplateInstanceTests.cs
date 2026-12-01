using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using CupriFace.Binding;
using Xunit;
using Xunit.Abstractions;

namespace CupriFace.Tests;

/// <summary>
/// A rebuild makes its bound DOM in one pass from the template, and carries hidden elements over
/// from the rebuild before. These hold it to the one thing that matters: <b>the DOM is the DOM the
/// old two steps made</b> — a deep clone of the template, then <see cref="BindingEngine.Apply(IDocument, object, Func{string, double}?)"/>
/// over the clone — after any sequence of model changes, with anything hidden or shown.
///
/// <para>The reference is the public binder, which is unchanged and still what the doctor and
/// anything outside a document uses; the subject is whatever a document hands
/// <see cref="CupriDocument.OnRebuilt"/>. No components are registered and no element here is a
/// control, so the DOM a document reports after expansion is its bound DOM.</para>
/// </summary>
public class TemplateInstanceTests(ITestOutputHelper output)
{
    private sealed class Row
    {
        public string Name { get; set; } = "";
        public int Count { get; set; }
        public bool Flag { get; set; }
        public List<string> Tags { get; set; } = [];
    }

    private sealed class Model
    {
        public string Title { get; set; } = "Inventory";
        public string Shown { get; set; } = "block";
        public string Other { get; set; } = "none";
        public string Note { get; set; } = "first";
        public double Price { get; set; } = 12.5;
        public int Total { get; set; } = 3;
        public bool Ready { get; set; }
        public string? Missing { get; set; }
        public string Email { get; set; } = "";
        public List<Row> Rows { get; set; } =
        [
            new() { Name = "bolt", Count = 4, Tags = ["m6", "steel"] },
            new() { Name = "nut", Count = 0, Flag = true },
            new() { Name = "washer", Count = 12, Tags = ["m6"] },
        ];
        public int NotAList { get; set; } = 7;
    }

    private const string Template = """
        <html><head><style>.x { color: red; }</style></head>
        <body class="page {{Shown}}" data-total="{{Total}}">
          <!-- a comment survives -->
          <h1 title="{{Title}}">{{Title}} — {{Total}} items at {{Price}}</h1>
          <p>plain text, nothing bound</p>
          <input value="{{Note}}" class="field">
          <div class="page-a" style="display:{{Shown}}">
            <span>{{Note}}</span>
            <ul><li data-repeat="Rows" class="row {{Name}}" data-flag="{{Flag}}">{{Name}} x{{Count}} of {{Total}}
                  <b data-repeat="Tags">{{.}} for {{Name}}</b>
                  <i style="display:{{Other}}">hidden per row: {{Name}}</i></li></ul>
          </div>
          <div class="page-b" style="display:{{Other}}">
            <p>static inside a page that can hide</p>
            <span>{{Note}} / {{Ready}} / {{Missing}}</span>
            <input value="{{Email}}" required>
            <div style="display:none"><em>always hidden, {{Title}}</em></div>
            <ol><li data-repeat="Rows">{{Name}}:{{Count}}</li></ol>
          </div>
          <div class="static-hidden" style="display:none"><p>never shown, never bound</p></div>
          <div data-repeat="NotAList">not a collection</div>
          <div data-repeat="Nowhere">no such path</div>
          <footer style="color:{{Missing}}">{{ Title }}{{Title}}</footer>
        </body></html>
        """;

    /// <summary>The DOM the old pipeline made: clone the parsed template, bind the clone.</summary>
    private static string Reference(string template, object model)
    {
        using var parsed = new HtmlParser().ParseDocument(template);
        using var clone = (IDocument)parsed.Clone();
        BindingEngine.Apply(clone, model);
        return clone.DocumentElement.OuterHtml;
    }

    private static (CupriDocument Doc, Func<string> Dom) Load(string template, object model) =>
        Load(template, model, out _);

    /// <param name="live">The rebuilt DOM as it stands when asked, after everything a rebuild does
    /// to it once it is bound (validation messages, the input-profile class on the body).</param>
    private static (CupriDocument Doc, Func<string> Dom) Load(string template, object model, out Func<string> live)
    {
        var doc = CupriDocument.Load(template, "");
        var html = "";
        IDocument? last = null;
        // A refresh that only changed values is written into the document as it stands, which by
        // then also carries the one thing a rebuild adds to the body once it is bound: the
        // pointer-profile class. Taken out, so both kinds of refresh are held to the same DOM.
        doc.OnRebuilt(dom =>
        {
            html = dom.DocumentElement.OuterHtml.Replace(" class=\"cupri-fine\"", "").Replace(" cupri-fine\"", "\"");
            last = dom;
        });
        doc.Bind(model);
        live = () => last!.DocumentElement.OuterHtml;
        return (doc, () => html);
    }

    [Fact]
    public void A_rebuild_makes_the_DOM_that_clone_then_bind_made()
    {
        var model = new Model();
        var (doc, dom) = Load(Template, model);
        using var _ = doc;

        Assert.Equal(Reference(Template, model), dom());
        Assert.Contains("bolt x4 of 3", dom());                  // an outer name answered inside a repeat
        Assert.Contains("data-bind-value=\"Note\"", dom());       // the two-way link a pure binding records
    }

    [Fact]
    public void It_stays_that_DOM_through_every_kind_of_change()
    {
        var model = new Model();
        var (doc, dom) = Load(Template, model);
        using var _ = doc;

        var steps = new (string What, Action Change)[]
        {
            ("nothing", () => { }),
            ("a value bound on a visible page", () => model.Note = "second"),
            ("the pages swapped", () => { model.Shown = "none"; model.Other = "block"; }),
            ("a value bound on the page now hidden", () => model.Note = "third"),
            ("nothing, again", () => { }),
            ("a row added", () => model.Rows.Add(new Row { Name = "rivet", Count = 1, Tags = ["a", "b", "c"] })),
            ("a row's value", () => model.Rows[0].Count = 99),
            ("a row removed", () => model.Rows.RemoveAt(1)),
            ("the list emptied", () => model.Rows.Clear()),
            ("the pages swapped back", () => { model.Shown = "block"; model.Other = "none"; }),
            ("both hidden", () => model.Shown = "none"),
            ("a number and a bool", () => { model.Price = 0.1 + 0.2; model.Ready = true; model.Total = -4; }),
            ("a null made a value", () => model.Missing = "blue"),
            ("rows back", () => model.Rows.AddRange([new Row { Name = "a" }, new Row { Name = "b", Tags = ["t"] }])),
            ("both shown", () => { model.Shown = "block"; model.Other = "block"; }),
        };
        foreach (var (what, change) in steps)
        {
            change();
            doc.Refresh();
            Assert.True(Reference(Template, model) == dom(), $"the DOM differs after: {what}");
            output.WriteLine($"{what,-40} carried {doc.LastRebuild.HiddenCarried}, made {doc.LastRebuild.HiddenMade}");
        }
    }

    [Fact]
    public void A_hidden_element_is_carried_over_while_nothing_it_binds_changes()
    {
        var model = new Model();                   // page-b is hidden, and holds a hidden div of its own
        var (doc, dom) = Load(Template, model);
        using var _ = doc;
        // Visible parts made every time, so that every hidden one is reached and counted on its
        // own: left on, an unchanged page is kept whole and what is hidden inside it with it.
        doc.ReuseUnchangedMarkup = false;
        doc.Refresh();

        doc.Refresh();
        // page-b and the never-shown div are carried whole; the three per-row hidden <i> elements
        // are inside a visible page and are carried one by one.
        Assert.Equal(0, doc.LastRebuild.HiddenMade);
        Assert.Equal(5, doc.LastRebuild.HiddenCarried);

        model.Title = "Stock";                    // bound in the visible heading AND inside page-b's hidden div
        doc.Refresh();
        // page-b is made again because a binding under it moved, and the hidden div inside it with it.
        Assert.Equal(2, doc.LastRebuild.HiddenMade);
        Assert.Equal(4, doc.LastRebuild.HiddenCarried);
        Assert.Contains("always hidden, Stock", dom());

        doc.Refresh();                            // and carried again once it has settled
        Assert.Equal(0, doc.LastRebuild.HiddenMade);
    }

    /// <summary>What a rebuild leaves in the DOM for a hidden page is what it always left, which is
    /// why the page is carried rather than dropped: validation counts fields on a page that is not
    /// showing, as it does for a wizard's earlier steps.</summary>
    [Fact]
    public void Validation_still_sees_and_marks_a_field_on_a_hidden_page()
    {
        var model = new Model();                   // Email is empty, required, and on hidden page-b
        using var doc = Load(Template, model, out var dom).Doc;
        doc.Refresh();

        Assert.False(doc.ValidateAll());
        Assert.Equal(1, Count(dom(), "cupri-field-error"));

        // The message was written INTO the hidden page. Carried over as it stood, the next rebuild
        // would write a second beside it; the page is noticed to have been touched and made again.
        doc.Refresh();
        Assert.Equal(1, Count(dom(), "cupri-field-error"));
        doc.Refresh();
        Assert.Equal(1, Count(dom(), "cupri-field-error"));

        model.Email = "a@b.c";
        Assert.True(doc.ValidateAll());
        Assert.Equal(0, Count(dom(), "cupri-field-error"));
    }

    [Fact]
    public void A_template_with_nothing_that_can_hide_and_one_with_nothing_bound_both_come_out_right()
    {
        const string plain = "<body><div class='a'><p>one</p><p>two <b>three</b></p></div></body>";
        const string bound = "<body><p data-repeat='Rows'>{{Name}}</p><div>{{Title}}</div></body>";
        var model = new Model();

        var (a, domA) = Load(plain, model);
        using var _a = a;
        a.Refresh();
        Assert.Equal(Reference(plain, model), domA());

        var (b, domB) = Load(bound, model);
        using var _b = b;
        model.Title = "changed";
        b.Refresh();
        Assert.Equal(Reference(bound, model), domB());
    }

    private static int Count(string html, string needle)
    {
        var n = 0;
        for (var i = html.IndexOf(needle, StringComparison.Ordinal); i >= 0;
             i = html.IndexOf(needle, i + needle.Length, StringComparison.Ordinal)) n++;
        return n;
    }
}
