using Bifrost.Core.ClientManagement;

namespace Bifrost.ConsoleApp
{
    class Program
    {
        static void Main(string[] args)
        {
            Console.WriteLine("Starting...");

            ClientLauncher clientLauncher = new();

            string dir = args.Length > 0 ? args[0] : Directory.GetCurrentDirectory();
            Console.WriteLine($"Directory: {dir}");

            ClientLauncherInitializationResult result = clientLauncher.Initialize(dir);
            Console.WriteLine(ClientLauncher.GetInitializationResultText(result));
            if (result != ClientLauncherInitializationResult.Success)
            {
                Console.ReadLine();
                return;
            };

            Console.WriteLine($"Version: {clientLauncher.ClientMetadata.Version}");

            foreach (string arg in clientLauncher.LaunchConfig.ToLaunchArguments(new(), ClientFlags.None))
                Console.WriteLine(arg);

            clientLauncher.UpdateGameFiles();

            var serverFiles = clientLauncher.PrepareServerFiles(Console.WriteLine);
            if (serverFiles.Success == false)
            {
                Console.WriteLine(serverFiles.Message);
                Console.ReadLine();
                return;
            }

            if (serverFiles.NewMods.Count > 0)
                Console.WriteLine(serverFiles.Message);

            Console.WriteLine("Launching...");

            if (clientLauncher.Launch())
                Console.WriteLine("Launched successfully");
            else
                Console.WriteLine("Launch failed. Make sure you initialized game directory!");

            Console.WriteLine("Finished");
            Console.ReadLine();
        }
    }
}
