namespace CupriFace.Shell;

// Shared with headless tests through DesktopHosting.props.
internal sealed class RenderFrameLifetime
{
    public bool IsRendering { get; private set; }
    public bool SurfaceInvalidated { get; private set; }

    public bool TryBegin()
    {
        if (IsRendering) return false;
        IsRendering = true;
        return true;
    }

    public void InvalidateSurface(Action release)
    {
        if (IsRendering) SurfaceInvalidated = true;
        else release();
    }

    public void End(Action release)
    {
        try
        {
            if (SurfaceInvalidated) release();
        }
        finally
        {
            SurfaceInvalidated = false;
            IsRendering = false;
        }
    }
}
