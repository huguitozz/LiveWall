using System;
using System.Runtime;

namespace LiveWall.Services;

public static class MemoryService
{
    /// <summary>
    /// Recolección compactante y bloqueante (dos pasadas, con los finalizadores entre medias).
    /// Solo se llama al cerrar la ventana de ajustes, nunca desde un temporizador.
    /// </summary>
    public static void Trim()
    {
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
        catch
        {
            // es solo una optimización
        }
    }
}
