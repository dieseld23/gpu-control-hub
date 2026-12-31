namespace Hub.Core;

/// <summary>The tray icon: plain while every machine is free, with an amber dot while any is in use, a red dot while PC
/// Game mode is on (that wins: it is the thing to notice).</summary>
public enum TrayLook
{
    Free, InUse, GameMode,
}

public static class TrayLooks
{
    public static TrayLook Of(int inUse, bool gameMode) => gameMode ? TrayLook.GameMode : inUse > 0 ? TrayLook.InUse : TrayLook.Free;
}
