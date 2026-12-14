namespace ClaudeSwitcher;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        // Started by the previous version after an update: let it exit first.
        Updater.FinishUpdate(args);

        // One tray icon per Windows session is enough.
        using var mutex = new Mutex(initiallyOwned: true, @"Local\ClaudeSwitcher.SingleInstance", out bool isFirstInstance);
        if (!isFirstInstance)
            return;

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayApplicationContext());
    }
}
