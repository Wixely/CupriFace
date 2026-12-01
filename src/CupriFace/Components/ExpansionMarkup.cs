using AngleSharp.Dom;
using AngleSharp.Html.Parser;

namespace CupriFace.Components;

/// <summary>
/// <c>el.Markup = "…"</c>: what a component writes instead of <c>el.InnerHtml = "…"</c> when it
/// expands. Same result, without parsing the same string again on the next rebuild.
///
/// <para><b>Why it exists.</b> A document rebuilds on every click, keystroke and model change, and
/// each rebuild expands every component on the page. A component expands by building a string of
/// HTML and assigning it, and the assignment is a parse: a tokenizer, a tree builder and a scratch
/// document, for a switch's one <c>&lt;div&gt;</c> as much as for a table. The string is nearly
/// always the one the same component produced last time — an unchanged control produces unchanged
/// markup — so the parsed nodes are kept, keyed by the string, and handed out as copies.</para>
///
/// <para><b>It is keyed on the OUTPUT, which is what makes it safe to use blindly.</b> Nothing is
/// assumed about what a component read to decide its markup — its attributes, its parent, the
/// clock. Whatever it read, it produced this string, and the nodes are what this string parses to.
/// The parent's tag is part of the key because HTML parses a fragment differently inside a
/// <c>&lt;table&gt;</c> or a <c>&lt;select&gt;</c> than inside a <c>&lt;div&gt;</c>.</para>
///
/// <para>Per thread, so documents built on different threads share nothing; bounded, so a control
/// whose markup never repeats (a clock) cannot grow it without limit; and a string is only kept
/// the second time it is seen, so that control costs one hash rather than a copy per rebuild.</para>
/// </summary>
public static class ExpansionMarkup
{
    extension(IElement el)
    {
        /// <summary>The element's children, as HTML. Reading is <c>InnerHtml</c>; writing replaces
        /// the children with what the string parses to, from a cache when the same string has been
        /// parsed for the same kind of element before.</summary>
        public string Markup
        {
            get => el.InnerHtml;
            set => Set(el, value);
        }
    }

    /// <summary>Strings longer than this are parsed every time: a big fragment is usually a
    /// document's worth of content (Markdown, a table) that changes when it changes at all.</summary>
    private const int LongestCached = 8 * 1024;

    /// <summary>Total characters of markup the cache holds before it starts again from empty.</summary>
    private const int Budget = 2 * 1024 * 1024;

    [ThreadStatic] private static Dictionary<(string Tag, string Html), INode[]>? t_parsed;
    [ThreadStatic] private static HashSet<(string Tag, string Html)>? t_seenOnce;
    [ThreadStatic] private static IDocument? t_home;
    [ThreadStatic] private static int t_held;

    /// <summary>Fragments handed out from the cache and parsed afresh, on this thread — for a test
    /// or a benchmark to see whether the cache is doing anything.</summary>
    public static (long Reused, long Parsed) Counters => (t_reused, t_parsedCount);
    [ThreadStatic] private static long t_reused;
    [ThreadStatic] private static long t_parsedCount;

    /// <summary>Forget everything this thread has kept.</summary>
    public static void Clear()
    {
        t_parsed?.Clear();
        t_seenOnce?.Clear();
        t_held = 0;
    }

    private static void Set(IElement el, string html)
    {
        html ??= "";
        // Nothing to parse: no tag and no entity means the string IS the text.
        if (html.AsSpan().IndexOfAny('<', '&') < 0)
        {
            el.TextContent = html;
            return;
        }
        if (html.Length > LongestCached || el.Owner is not { } owner)
        {
            t_parsedCount++;
            el.InnerHtml = html;
            return;
        }

        var key = (el.LocalName, html);
        var parsed = t_parsed ??= new();
        if (parsed.TryGetValue(key, out var kept))
        {
            t_reused++;
            while (el.LastChild is { } last) el.RemoveChild(last);
            // Import copies into the element's own document, so nothing here ever points at ours.
            foreach (var node in kept) el.AppendChild(owner.Import(node, deep: true));
            return;
        }

        t_parsedCount++;
        el.InnerHtml = html;

        var seen = t_seenOnce ??= new();
        if (!seen.Remove(key))
        {
            // First sighting. Markup that never repeats would otherwise pay for a copy it never uses.
            if (seen.Count > 4096) seen.Clear();
            seen.Add(key);
            return;
        }
        if (t_held + html.Length > Budget) { parsed.Clear(); t_held = 0; }
        // Kept in a document of our own. A copy left belonging to the caller's document would hold
        // that whole document — every rebuild's — alive for as long as the entry lasted.
        var home = t_home ??= new HtmlParser().ParseDocument("");
        var children = el.ChildNodes;
        var copy = new INode[children.Length];
        for (var i = 0; i < copy.Length; i++) copy[i] = home.Import(children[i], deep: true);
        parsed[key] = copy;
        t_held += html.Length;
    }
}
