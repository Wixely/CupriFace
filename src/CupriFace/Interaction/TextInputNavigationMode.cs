namespace CupriFace.Interaction;

/// <summary>How unmodified arrow keys behave in single-line text and password fields.</summary>
public enum TextInputNavigationMode
{
    /// <summary>Arrows belong to the editor. The default preserves existing applications.</summary>
    Edit,

    /// <summary>Up/Down leaves the field; Left/Right leaves only at the text boundary with no
    /// selection. Numeric fields, multiline editors, suggestion lists and IME composition retain
    /// their editing behaviour.</summary>
    NavigateAtBoundary,
}
