using AngleSharp.Css.Dom;
using AngleSharp.Css.Parser;
using AngleSharp.Dom;

namespace CupriFace.Style;

/// <summary>The interaction states the engine publishes as marker attributes (see
/// <see cref="CssParser"/>, which rewrites <c>:hover</c> and friends to them).</summary>
internal enum InteractionState { Hover, Active, Focus }

/// <summary>
/// Answers one question about a stylesheet: <i>if this element gains or loses an interaction state,
/// can any rule tell?</i>
///
/// <para>A state change used to mean a restyle of the whole document, unconditionally — a pointer
/// crossing a paragraph, a panel and a heading re-resolved every node's style three times and threw
/// the layout away each time, though no rule mentions any of the three. Only a change on an element
/// some rule is WATCHING can alter a computed style, and that is cheap to know.</para>
///
/// <para><b>What makes it sound.</b> A selector is compounds joined by combinators, and a compound
/// is a test of ONE element. The compound <c>.btn[data-hover]</c> changes its answer for an element
/// exactly when that element's hover changes and the element satisfies the rest of it, <c>.btn</c>.
/// Nothing else in any rule moves when a state attribute does. So for each state this keeps the
/// "rest" of every compound that names it, and a change on an element matching none of them leaves
/// every rule matching exactly what it matched before — including rules that style a descendant or
/// a sibling of the hovered element, which is why the test is on the compound and not the rule.</para>
///
/// <para><b>Anything not understood means "yes".</b> The state inside a functional pseudo-class
/// (<c>:not(:hover)</c>, <c>:has(:focus)</c>), written in a form other than the bare attribute, or
/// in a compound that will not compile once the state is removed, makes that state always count —
/// which is merely the old behaviour.</para>
/// </summary>
internal sealed class StateSensitivity
{
    private static readonly CssSelectorParser Parser = new();
    private static readonly string[] Attributes = ["data-hover", "data-active", "data-focus"];

    private readonly bool[] _always = new bool[3];
    private readonly List<ISelector>[] _watchers = [[], [], []];

    public static StateSensitivity For(IReadOnlyList<CssRule> rules)
    {
        var result = new StateSensitivity();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var rule in rules)
        {
            if (rule.Compiled is null) continue; // never matches, so never reacts
            for (var state = 0; state < Attributes.Length; state++)
            {
                if (result._always[state] || !rule.Selector.Contains(Attributes[state], StringComparison.Ordinal)) continue;
                result.Add(state, rule.Selector, seen);
            }
        }
        return result;
    }

    /// <summary>Could a change of <paramref name="state"/> on <paramref name="element"/> change
    /// any computed style in the document?</summary>
    public bool Affects(InteractionState state, IElement? element)
    {
        if (element is null) return false;
        if (_always[(int)state]) return true;
        foreach (var watcher in _watchers[(int)state])
            if (watcher.Match(element, null)) return true;
        return false;
    }

    public bool Affects(InteractionState state, List<IElement> elements)
    {
        if (elements.Count == 0) return false;
        if (_always[(int)state]) return true;
        foreach (var e in elements) if (Affects(state, e)) return true;
        return false;
    }

    private void Add(int state, string selector, HashSet<string> seen)
    {
        var marker = "[" + Attributes[state] + "]";
        foreach (var compound in Compounds(selector))
        {
            if (!compound.Text.Contains(Attributes[state], StringComparison.Ordinal)) continue;
            var rest = compound.Text.Replace(marker, "", StringComparison.Ordinal);
            // Inside parentheses the state is an argument to something (:not, :is, :has) and the
            // compound's answer no longer follows the element's own attribute. Still present after
            // the bare marker is removed, it was spelled some other way ([data-hover=""]).
            if (compound.StateInParens(Attributes[state]) || rest.Contains(Attributes[state], StringComparison.Ordinal))
            {
                _always[state] = true;
                return;
            }
            if (rest.Length == 0) rest = "*"; // `:hover` on its own: every element is watched
            if (!seen.Add(state + rest)) continue;
            ISelector? compiled;
            try { compiled = Parser.ParseSelector(rest); }
            catch { compiled = null; }
            if (compiled is null) { _always[state] = true; return; }
            _watchers[state].Add(compiled);
        }
    }

    private readonly record struct Compound(string Text)
    {
        public bool StateInParens(string attribute)
        {
            var depth = 0;
            for (var i = 0; i < Text.Length; i++)
            {
                if (Text[i] == '(') depth++;
                else if (Text[i] == ')') depth--;
                else if (depth > 0 && string.CompareOrdinal(Text, i, attribute, 0, attribute.Length) == 0) return true;
            }
            return false;
        }
    }

    // Split at the combinators — whitespace, '>', '+', '~' — that are not inside brackets or
    // parentheses (`[lang~=en]`, `:nth-child(2n+1)` and `:is(a > b)` each carry one that is not a
    // combinator of this selector).
    private static IEnumerable<Compound> Compounds(string selector)
    {
        int round = 0, square = 0, start = 0;
        for (var i = 0; i < selector.Length; i++)
        {
            var c = selector[i];
            if (c == '(') round++;
            else if (c == ')') round--;
            else if (c == '[') square++;
            else if (c == ']') square--;
            else if (round == 0 && square == 0 && (char.IsWhiteSpace(c) || c is '>' or '+' or '~'))
            {
                if (i > start) yield return new Compound(selector[start..i]);
                start = i + 1;
            }
        }
        if (selector.Length > start) yield return new Compound(selector[start..]);
    }
}
