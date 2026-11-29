using System;

namespace LiveWall.Services;

public static class MemoryService
{
    /// <summary>Sugiere una recolección ligera en segundo plano al cerrar la ventana de ajustes.</summary>
    public static void Trim()
    {
        try
        {
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        }
        catch
        {
            // es solo una optimización
        }
    }
}
