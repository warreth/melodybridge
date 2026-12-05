namespace MelodyBridge.Core;

/// <summary>The real phases of one hand-picked download. The picker may show
/// only these; it never invents a byte percentage.</summary>
public enum SourcePickPhase
{
    Downloading,
    Verifying,
}
