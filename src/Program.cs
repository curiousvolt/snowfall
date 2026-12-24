namespace Snowfall;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        // Only one copy at a time, so you never get two snowstorms stacked on top of each other.
        using var mutex = new Mutex(initiallyOwned: true, "Snowfall.DesktopOverlay.SingleInstance", out bool isFirstCopy);
        if (!isFirstCopy)
        {
            MessageBox.Show(
                "Snowfall is already running.\n\nLook for the snowflake icon near the clock (you may need to click the ^ arrow).",
                "Snowfall", MessageBoxButtons.OK, MessageBoxIcon.Information);
            return;
        }

        ApplicationConfiguration.Initialize();
        Native.timeBeginPeriod(1);
        try
        {
            Application.Run(new OverlayForm());
        }
        finally
        {
            Native.timeEndPeriod(1);
        }
    }
}
