using System.Runtime.InteropServices;

namespace StatPorteria.App;

/// <summary>Minutos sin teclado ni ratón en el PC (para instalar actualizaciones solo cuando nadie lo está usando).</summary>
internal static class Inactividad
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LastInputInfo
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LastInputInfo info);

    public static double Minutos()
    {
        var info = new LastInputInfo { cbSize = (uint)Marshal.SizeOf<LastInputInfo>() };
        if (!GetLastInputInfo(ref info)) return 0;
        return unchecked((uint)Environment.TickCount - info.dwTime) / 60_000.0;
    }
}
