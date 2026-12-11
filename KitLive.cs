namespace PhysPropKit;

/// <summary>Prints the liveness marker once per process, from whichever kit type is used first.</summary>
internal static class KitLive
{
    private static int _announced;

    public static void Announce()
    {
        if (System.Threading.Interlocked.Exchange(ref _announced, 1) == 0)
            Godot.GD.Print("[PhysPropKit] live");
    }
}
