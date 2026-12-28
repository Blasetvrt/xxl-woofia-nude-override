using System.Diagnostics;
using System.IO.Compression;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;

internal static class Program
{
    private const string AppId = "5029600";
    private const string ExeName = "xxlwoofia";
    private static readonly byte[] Il2CppMagic = { 0xAF, 0x1B, 0xB1, 0xFA };
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient();
        client.DefaultRequestHeaders.UserAgent.ParseAdd("WoofiaNudeOverride-Installer");
        client.Timeout = TimeSpan.FromMinutes(10);
        return client;
    }

    private static async Task<int> Main(string[] args)
    {
        try
        {
            string gameDir = FindGameDir(args);
            if (gameDir == null)
                throw new InstallerException(
                    "XXL WOOFIA was not found in any Steam library. " +
                    "Install it from Steam first, or pass --game \"<path to game folder>\".");
            Console.WriteLine($"Game: {gameDir}");
            if (FindGameProcess() != null)
                throw new InstallerException(
                    "The game is running. Close it and run the installer again.");

            await EnsureMelonLoaderAsync(gameDir);
            await EnsurePatchedInteropAsync(gameDir);
            await EnsureAssembliesAsync(gameDir);
            InstallModDll(gameDir);
            Console.WriteLine();
            Console.WriteLine("Done. Launch the game from Steam.");
            Console.WriteLine("Press F9 in game to toggle erect/flaccid.");
            return 0;
        }
        catch (InstallerException ex)
        {
            Console.Error.WriteLine($"ERROR: {ex.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"ERROR: {ex.Message}");
            return 1;
        }
    }

    private sealed class InstallerException : Exception
    {
        public InstallerException(string message) : base(message)
        {
        }
    }

    private static string FindGameDir(string[] args)
    {
        for (int i = 0; i < args.Length - 1; i++)
        {
            if (args[i] == "--game" && File.Exists(Path.Combine(args[i + 1], ExeName + ".exe")))
                return Path.GetFullPath(args[i + 1]);
        }

        var roots = new List<string>();
        foreach (string root in SteamRoots())
            if (!roots.Contains(root))
                roots.Add(root);

        var libraries = new List<string>();
        foreach (string root in roots)
        {
            libraries.Add(root);
            string vdf = Path.Combine(root, "steamapps", "libraryfolders.vdf");
            if (!File.Exists(vdf))
                continue;
            string text = File.ReadAllText(vdf);
            foreach (Match match in Regex.Matches(text, "\"path\"\\s*\"([^\"]+)\""))
                libraries.Add(match.Groups[1].Value.Replace("\\\\", "\\"));
        }

        foreach (string library in libraries.Distinct())
        {
            string manifest = Path.Combine(library, "steamapps", $"appmanifest_{AppId}.acf");
            if (!File.Exists(manifest))
                continue;
            Match match = Regex.Match(File.ReadAllText(manifest),
                "\"installdir\"\\s*\"([^\"]+)\"");
            if (!match.Success)
                continue;
            string candidate = Path.Combine(library, "steamapps", "common", match.Groups[1].Value);
            if (File.Exists(Path.Combine(candidate, ExeName + ".exe")))
                return candidate;
        }

        foreach (string root in roots)
        {
            string candidate = Path.Combine(root, "steamapps", "common", ExeName);
            if (File.Exists(Path.Combine(candidate, ExeName + ".exe")))
                return candidate;
        }
        return null;
    }

    private static IEnumerable<string> SteamRoots()
    {
        var roots = new List<string>();
        try
        {
            using RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam");
            if (key?.GetValue("SteamPath") is string path)
                roots.Add(path.Replace('/', '\\'));
        }
        catch
        {
        }
        try
        {
            using RegistryKey key = Registry.LocalMachine.OpenSubKey(
                @"SOFTWARE\WOW6432Node\Valve\Steam");
            if (key?.GetValue("InstallPath") is string path)
                roots.Add(path);
        }
        catch
        {
        }
        roots.Add(@"C:\Program Files (x86)\Steam");
        roots.Add(@"C:\Program Files\Steam");
        return roots;
    }

    private static string FindSteamExe()
    {
        foreach (string root in SteamRoots())
        {
            string candidate = Path.Combine(root, "steam.exe");
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static Process FindGameProcess()
    {
        Process[] processes = Process.GetProcessesByName(ExeName);
        return processes.Length > 0 ? processes[0] : null;
    }

    private static void KillGame()
    {
        foreach (Process process in Process.GetProcessesByName(ExeName))
        {
            try
            {
                process.Kill(true);
                process.WaitForExit(15000);
            }
            catch
            {
            }
        }
        for (int i = 0; i < 20 && FindGameProcess() != null; i++)
            Thread.Sleep(1000);
    }

    private static void LaunchGame()
    {
        string steam = FindSteamExe();
        if (steam == null)
            throw new InstallerException("steam.exe was not found.");
        Process.Start(new ProcessStartInfo(steam, $"-applaunch {AppId}")
        {
            UseShellExecute = true
        });
    }

    private static async Task EnsureMelonLoaderAsync(string gameDir)
    {
        string melonLoaderDir = Path.Combine(gameDir, "MelonLoader");
        if (Directory.Exists(melonLoaderDir) &&
            File.Exists(Path.Combine(melonLoaderDir, "net6", "MelonLoader.dll")))
        {
            Console.WriteLine("MelonLoader: already installed.");
            return;
        }

        Console.WriteLine("MelonLoader: downloading the official release...");
        string api = "https://api.github.com/repos/LavaGang/MelonLoader/releases/latest";
        string json = await Http.GetStringAsync(api);
        string downloadUrl = null;
        using JsonDocument document = JsonDocument.Parse(json);
        foreach (JsonElement asset in document.RootElement.GetProperty("assets").EnumerateArray())
        {
            string name = asset.GetProperty("name").GetString();
            if (name != null && name.Equals("MelonLoader.x64.zip", StringComparison.OrdinalIgnoreCase))
                downloadUrl = asset.GetProperty("browser_download_url").GetString();
        }
        if (downloadUrl == null)
            throw new InstallerException(
                "MelonLoader.x64.zip was not found in the latest MelonLoader release. " +
                "Install MelonLoader manually from https://melonwiki.xyz and run this again.");

        string zipPath = Path.Combine(Path.GetTempPath(), "MelonLoader.x64.zip");
        await DownloadAsync(downloadUrl, zipPath);
        ZipFile.ExtractToDirectory(zipPath, gameDir, true);
        File.Delete(zipPath);
        Console.WriteLine("MelonLoader: installed.");
    }

    private static async Task DownloadAsync(string url, string destination)
    {
        using HttpResponseMessage response = await Http.GetAsync(url,
            HttpCompletionOption.ResponseHeadersRead);
        response.EnsureSuccessStatusCode();
        await using FileStream file = File.Create(destination);
        await response.Content.CopyToAsync(file);
    }

    private static byte[] ReadPayload(string fileName)
    {
        Assembly assembly = Assembly.GetExecutingAssembly();
        foreach (string name in assembly.GetManifestResourceNames())
        {
            if (!name.EndsWith(fileName, StringComparison.OrdinalIgnoreCase))
                continue;
            using Stream stream = assembly.GetManifestResourceStream(name);
            if (stream == null)
                continue;
            using var memory = new MemoryStream();
            stream.CopyTo(memory);
            return memory.ToArray();
        }

        string baseDir = AppContext.BaseDirectory;
        foreach (string candidate in new[]
        {
            Path.Combine(baseDir, fileName),
            Path.Combine(baseDir, "payload", fileName),
            Path.Combine(Directory.GetCurrentDirectory(), fileName),
            Path.Combine(Directory.GetCurrentDirectory(), "payload", fileName)
        })
        {
            if (File.Exists(candidate))
                return File.ReadAllBytes(candidate);
        }
        return null;
    }

    private static void InstallModDll(string gameDir)
    {
        byte[] dll = ReadPayload("WoofiaNudeOverride.dll");
        if (dll == null)
            throw new InstallerException(
                "WoofiaNudeOverride.dll was not found embedded in the installer or next to it. " +
                "Download the full release zip and run the installer from it.");
        string modsDir = Path.Combine(gameDir, "Mods");
        Directory.CreateDirectory(modsDir);
        File.WriteAllBytes(Path.Combine(modsDir, "WoofiaNudeOverride.dll"), dll);
        Console.WriteLine("WoofiaNudeOverride.dll: installed to Mods.");
    }

    private static async Task EnsurePatchedInteropAsync(string gameDir)
    {
        string target = Path.Combine(gameDir, "MelonLoader", "net6", "Il2CppInterop.Runtime.dll");
        if (!File.Exists(target))
            throw new InstallerException(
                "MelonLoader\\net6\\Il2CppInterop.Runtime.dll is missing. " +
                "Launch the game once so MelonLoader finishes setting itself up, then run this again.");

        byte[] patched = ReadPayload("Il2CppInterop.Runtime.dll");
        if (patched == null)
            patched = await BuildPatchedInteropAsync();

        string backup = target + ".original";
        if (!File.Exists(backup))
            File.Copy(target, backup);
        File.WriteAllBytes(target, patched);
        Console.WriteLine("Il2CppInterop.Runtime: HybridCLR-patched build installed " +
            "(original kept as Il2CppInterop.Runtime.dll.original).");
    }

    private static async Task<byte[]> BuildPatchedInteropAsync()
    {
        string dotnet = FindOnPath("dotnet.exe") ?? FindOnPath("dotnet");
        if (dotnet == null)
            throw new InstallerException(
                "No prebuilt patched Il2CppInterop.Runtime.dll was bundled and the .NET SDK " +
                "was not found to build one. Install the .NET 8 SDK from " +
                "https://dotnet.microsoft.com/download and run this again, or use the " +
                "full release zip which bundles the patched DLL.");

        string work = Path.Combine(Path.GetTempPath(), "WoofiaNudeOverride-interop");
        if (Directory.Exists(work))
            Directory.Delete(work, true);
        Directory.CreateDirectory(work);
        string zipPath = Path.Combine(work, "interop.zip");
        Console.WriteLine("Il2CppInterop: downloading source to build the HybridCLR patch...");
        await DownloadAsync(
            "https://github.com/BepInEx/Il2CppInterop/archive/refs/heads/master.zip", zipPath);
        ZipFile.ExtractToDirectory(zipPath, work);
        string sourceDir = Directory.GetDirectories(work)
            .FirstOrDefault(d => Path.GetFileName(d).StartsWith("Il2CppInterop-"));
        if (sourceDir == null)
            throw new InstallerException("The Il2CppInterop source download was not recognized.");

        string hook = Path.Combine(sourceDir, "Il2CppInterop.Runtime", "Injection", "Hooks",
            "MetadataCache_GetTypeInfoFromTypeDefinitionIndex_Hook.cs");
        string text = File.ReadAllText(hook);
        text = text.Replace("return FindGetTypeInfoFromTypeDefinitionIndex();",
            "return IntPtr.Zero;");
        if (!text.Contains("TargetMethodNotFound"))
        {
            text = text.Replace("public override MethodDelegate GetDetour() => Hook;",
                "public override MethodDelegate GetDetour() => Hook;\n\n" +
                "        public override void TargetMethodNotFound() { }");
        }
        File.WriteAllText(hook, text, new UTF8Encoding(false));

        string project = Path.Combine(sourceDir, "Il2CppInterop.Runtime",
            "Il2CppInterop.Runtime.csproj");
        int exitCode = Run(dotnet, $"build \"{project}\" -c Release -f net6.0");
        if (exitCode != 0)
            throw new InstallerException("Building the patched Il2CppInterop.Runtime failed.");

        string dll = Directory.GetFiles(work, "Il2CppInterop.Runtime.dll",
            SearchOption.AllDirectories).FirstOrDefault();
        if (dll == null)
            throw new InstallerException("The patched Il2CppInterop.Runtime.dll was not produced.");
        return File.ReadAllBytes(dll);
    }

    private static string FindOnPath(string fileName)
    {
        string pathVariable = Environment.GetEnvironmentVariable("PATH") ?? "";
        foreach (string dir in pathVariable.Split(';'))
        {
            if (string.IsNullOrWhiteSpace(dir))
                continue;
            string candidate = Path.Combine(dir.Trim(), fileName);
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    private static int Run(string fileName, string arguments)
    {
        using Process process = Process.Start(new ProcessStartInfo(fileName, arguments)
        {
            UseShellExecute = false
        });
        process.WaitForExit();
        return process.ExitCode;
    }

    private static async Task EnsureAssembliesAsync(string gameDir)
    {
        string assembliesDir = Path.Combine(gameDir, "MelonLoader", "Il2CppAssemblies");
        if (Directory.Exists(assembliesDir) &&
            Directory.GetFiles(assembliesDir, "*.dll").Length > 0)
        {
            FixLoaderConfig(gameDir);
            EnsureConfigHash(gameDir);
            Console.WriteLine("Il2CppAssemblies: already generated.");
            return;
        }

        string cpp2il = Path.Combine(gameDir, "MelonLoader", "Dependencies",
            "Il2CppAssemblyGenerator", "Cpp2IL", "Cpp2IL.exe");
        if (!File.Exists(cpp2il))
            await FetchCpp2IlAsync(gameDir, cpp2il);

        byte[] metadata = ExtractMetadataFromRunningGame(gameDir);
        ValidateWithCpp2Il(gameDir, cpp2il, metadata);
        GenerateAssemblies(gameDir, metadata);
        FixLoaderConfig(gameDir);
        EnsureConfigHash(gameDir);
        Console.WriteLine("Il2CppAssemblies: generated.");
    }

    private static async Task FetchCpp2IlAsync(string gameDir, string cpp2il)
    {
        Console.WriteLine("Cpp2IL: launching the game once so MelonLoader downloads it. " +
            "Do not close the game.");
        LaunchGame();
        DateTime deadline = DateTime.UtcNow.AddMinutes(5);
        try
        {
            while (DateTime.UtcNow < deadline)
            {
                if (File.Exists(cpp2il))
                    return;
                await Task.Delay(3000);
            }
            throw new InstallerException(
                "Cpp2IL did not appear after launching the game. " +
                "Check your connection and run the installer again.");
        }
        finally
        {
            KillGame();
        }
    }

    private static void ValidateWithCpp2Il(string gameDir, string cpp2il, byte[] metadata)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "WoofiaNudeOverride-cpp2il");
        if (Directory.Exists(tempDir))
            Directory.Delete(tempDir, true);
        Directory.CreateDirectory(tempDir);
        string metadataPath = Path.Combine(tempDir, "global-metadata.dat");
        File.WriteAllBytes(metadataPath, metadata);
        string outputDir = Path.Combine(tempDir, "out");
        string unityVersion = DetectUnityVersion(gameDir);
        string arguments =
            $"--force-binary-path \"{Path.Combine(gameDir, "GameAssembly.dll")}\" " +
            $"--force-metadata-path \"{metadataPath}\" " +
            $"--force-unity-version {unityVersion} " +
            $"--output-as dummydll --output-to \"{outputDir}\" " +
            "--use-processor attributeanalyzer attributeinjector";
        Console.WriteLine("Cpp2IL: validating the extracted metadata offline...");
        int exitCode = Run(cpp2il, arguments);
        int dllCount = Directory.Exists(outputDir)
            ? Directory.GetFiles(outputDir, "*.dll", SearchOption.AllDirectories).Length
            : 0;
        Console.WriteLine($"Cpp2IL: exit code {exitCode}, {dllCount} dummy DLLs.");
        if (dllCount == 0)
            throw new InstallerException(
                "Cpp2IL produced nothing from the extracted metadata. " +
                "The game may have updated; nothing was changed.");
    }

    private static string DetectUnityVersion(string gameDir)
    {
        try
        {
            string player = Path.Combine(gameDir, "UnityPlayer.dll");
            string version = FileVersionInfo.GetVersionInfo(player).FileVersion;
            if (!string.IsNullOrWhiteSpace(version))
            {
                Match match = Regex.Match(version, @"(\d+\.\d+\.\d+)");
                if (match.Success)
                    return match.Groups[1].Value + "f2";
            }
        }
        catch
        {
        }
        return "2022.3.62f2";
    }

    private static void GenerateAssemblies(string gameDir, byte[] metadata)
    {
        string metadataPath = Path.Combine(gameDir, ExeName + "_Data", "il2cpp_data",
            "Metadata", "global-metadata.dat");
        if (!File.Exists(metadataPath))
            throw new InstallerException($"global-metadata.dat was not found at {metadataPath}.");
        string backupPath = metadataPath + ".protected.bak";
        string originalHash = Sha512Hex(metadataPath);
        if (!File.Exists(backupPath))
            File.Copy(metadataPath, backupPath);

        bool generated = false;
        try
        {
            File.WriteAllBytes(metadataPath, metadata);
            DateTime startedAt = DateTime.UtcNow;
            Console.WriteLine("Generating assemblies: launching the game from Steam. " +
                "Do not close it.");
            LaunchGame();
            generated = WaitForGeneration(gameDir, startedAt);
        }
        finally
        {
            KillGame();
            File.Copy(backupPath, metadataPath, true);
            bool restored = Sha512Hex(metadataPath) == originalHash;
            Console.WriteLine($"Original metadata restored: {restored}.");
            if (!restored)
                throw new InstallerException(
                    $"The original metadata could not be restored automatically. " +
                    $"Copy {backupPath} over {metadataPath} manually before playing.");
        }

        string assembliesDir = Path.Combine(gameDir, "MelonLoader", "Il2CppAssemblies");
        if (!generated || !Directory.Exists(assembliesDir) ||
            Directory.GetFiles(assembliesDir, "*.dll").Length == 0)
            throw new InstallerException(
                "MelonLoader did not finish generating assemblies. " +
                "The original metadata was restored; run the installer again.");
    }

    private static bool WaitForGeneration(string gameDir, DateTime startedAt)
    {
        string logPath = Path.Combine(gameDir, "MelonLoader", "Latest.log");
        DateTime deadline = DateTime.UtcNow.AddMinutes(10);
        bool seenProcess = false;
        while (DateTime.UtcNow < deadline)
        {
            Process process = FindGameProcess();
            if (process != null)
                seenProcess = true;
            if (File.Exists(logPath) &&
                File.GetLastWriteTimeUtc(logPath) >= startedAt.AddSeconds(-2))
            {
                string log = ReadShared(logPath);
                if (log.Contains("Assembly Generation Successful") ||
                    log.Contains("Assembly is up to date"))
                    return true;
                if (log.Contains("Waiting for you to press enter"))
                    return false;
            }
            if (seenProcess && process == null)
            {
                Thread.Sleep(2000);
                return File.Exists(logPath) &&
                    ReadShared(logPath).Contains("Assembly Generation Successful");
            }
            Thread.Sleep(3000);
        }
        return false;
    }

    private static string ReadShared(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        catch
        {
            return "";
        }
    }

    private static string Sha512Hex(string path)
    {
        using SHA512 sha = SHA512.Create();
        using FileStream stream = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(stream));
    }

    private static void FixLoaderConfig(string gameDir)
    {
        string config = Path.Combine(gameDir, "UserData", "Loader.cfg");
        if (!File.Exists(config))
            return;
        string text = File.ReadAllText(config);
        string updated = Regex.Replace(text, @"(force_regeneration\s*=\s*)true", "${1}false");
        updated = Regex.Replace(updated, @"(force_offline_generation\s*=\s*)false", "${1}true");
        if (updated == text)
            return;
        File.Copy(config, config + ".bak", true);
        File.WriteAllText(config, updated);
        Console.WriteLine("Loader.cfg: force_regeneration=false, force_offline_generation=true.");
    }

    private static void EnsureConfigHash(string gameDir)
    {
        string assembliesDir = Path.Combine(gameDir, "MelonLoader", "Il2CppAssemblies");
        if (!Directory.Exists(assembliesDir) ||
            Directory.GetFiles(assembliesDir, "*.dll").Length == 0)
            return;
        string config = Path.Combine(gameDir, "MelonLoader", "Dependencies",
            "Il2CppAssemblyGenerator", "Config.cfg");
        string digest = Sha512Hex(Path.Combine(gameDir, "GameAssembly.dll"));
        string text = File.Exists(config) ? File.ReadAllText(config) : "";
        if (text.ToUpperInvariant().Contains(digest))
            return;
        string updated;
        if (Regex.IsMatch(text, "GameAssemblyHash\\s*="))
        {
            updated = Regex.Replace(text, "(GameAssemblyHash\\s*=\\s*\")[^\"]*(\")",
                "${1}" + digest + "${2}");
        }
        else if (text.Length > 0)
        {
            updated = text.TrimEnd() + $"\nGameAssemblyHash = \"{digest}\"\n";
        }
        else
        {
            updated = $"[Il2CppAssemblyGenerator]\nGameAssemblyHash = \"{digest}\"\n";
        }
        Directory.CreateDirectory(Path.GetDirectoryName(config));
        if (File.Exists(config))
            File.Copy(config, config + ".bak", true);
        File.WriteAllText(config, updated);
        Console.WriteLine("Config.cfg: GameAssembly hash recorded.");
    }

    private static byte[] ExtractMetadataFromRunningGame(string gameDir)
    {
        var disabled = new List<string>();
        foreach (string name in new[] { "version.dll", "winhttp.dll" })
        {
            string active = Path.Combine(gameDir, name);
            string off = active + ".disabled";
            if (File.Exists(active))
            {
                File.Move(active, off, true);
                disabled.Add(name);
            }
            else if (File.Exists(off))
            {
                disabled.Add(name);
            }
        }

        try
        {
            Console.WriteLine("Extracting decrypted metadata from the running game. " +
                "Launching from Steam without MelonLoader; do not close the game.");
            LaunchGame();
            DateTime deadline = DateTime.UtcNow.AddMinutes(4);
            int? pid = null;
            DateTime nextScan = DateTime.MinValue;
            while (DateTime.UtcNow < deadline)
            {
                Thread.Sleep(5000);
                Process process = FindGameProcess();
                if (process != null && pid == null)
                {
                    pid = process.Id;
                    Console.WriteLine($"Game running (PID {pid}); waiting for it to load...");
                    nextScan = DateTime.UtcNow.AddSeconds(20);
                }
                if (pid != null && process == null)
                    throw new InstallerException(
                        "The game closed before its metadata could be extracted.");
                if (pid != null && DateTime.UtcNow >= nextScan)
                {
                    byte[] metadata = ScanProcessMetadata(pid.Value);
                    if (metadata != null)
                    {
                        Console.WriteLine($"Metadata extracted: {metadata.Length} bytes.");
                        return metadata;
                    }
                    Console.WriteLine("Metadata not in memory yet; still waiting...");
                    nextScan = DateTime.UtcNow.AddSeconds(20);
                }
            }
            throw new InstallerException(pid == null
                ? "Steam did not start the game within 4 minutes."
                : "The decrypted metadata did not appear in memory within 4 minutes.");
        }
        finally
        {
            KillGame();
            foreach (string name in disabled)
            {
                string active = Path.Combine(gameDir, name);
                string off = active + ".disabled";
                if (File.Exists(off) && !File.Exists(active))
                    File.Move(off, active);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryBasicInformation
    {
        public IntPtr BaseAddress;
        public IntPtr AllocationBase;
        public uint AllocationProtect;
        public ushort PartitionId;
        public IntPtr RegionSize;
        public uint State;
        public uint Protect;
        public uint Type;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ReadProcessMemory(IntPtr process, IntPtr address,
        byte[] buffer, IntPtr size, out IntPtr bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr VirtualQueryEx(IntPtr process, IntPtr address,
        out MemoryBasicInformation buffer, IntPtr length);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr handle);

    private static byte[] ReadProcess(IntPtr handle, long address, int length)
    {
        var buffer = new byte[length];
        bool ok = ReadProcessMemory(handle, new IntPtr(address), buffer,
            new IntPtr(length), out IntPtr read);
        if (!ok || read.ToInt64() == 0)
            return null;
        if (read.ToInt64() == length)
            return buffer;
        var trimmed = new byte[read.ToInt64()];
        Array.Copy(buffer, trimmed, trimmed.Length);
        return trimmed;
    }

    private static bool MetadataTotal(byte[] head, out int total, out int version)
    {
        total = 0;
        version = 0;
        if (head == null || head.Length < 512)
            return false;
        for (int i = 0; i < 4; i++)
            if (head[i] != Il2CppMagic[i])
                return false;
        version = BitConverter.ToInt32(head, 4);
        long best = 0;
        for (int i = 8; i < 512; i += 8)
        {
            int offset = BitConverter.ToInt32(head, i);
            int length = BitConverter.ToInt32(head, i + 4);
            if (offset > 0 && offset < 200_000_000 && length > 0 && length < 200_000_000)
                best = Math.Max(best, (long)offset + length);
        }
        if (best <= 1_000_000 || best >= 100_000_000)
            return false;
        total = (int)best;
        return true;
    }

    private static byte[] ScanProcessMetadata(int pid)
    {
        IntPtr handle = OpenProcess(0x0400 | 0x0010, false, pid);
        if (handle == IntPtr.Zero)
            throw new InstallerException(
                "OpenProcess failed. Run the installer as administrator and try again.");
        try
        {
            var readable = new HashSet<uint> { 0x02, 0x04, 0x08, 0x20, 0x40, 0x80 };
            var candidates = new List<long>();
            long address = 0;
            int mbiSize = Marshal.SizeOf<MemoryBasicInformation>();
            while (VirtualQueryEx(handle, new IntPtr(address),
                       out MemoryBasicInformation mbi, new IntPtr(mbiSize)) != IntPtr.Zero)
            {
                long baseAddress = mbi.BaseAddress.ToInt64();
                long size = mbi.RegionSize.ToInt64();
                if (mbi.State == 0x1000 && readable.Contains(mbi.Protect & 0xFF) &&
                    (mbi.Protect & 0x100) == 0 && size > 0)
                {
                    long offset = 0;
                    byte[] overlap = Array.Empty<byte>();
                    while (offset < size)
                    {
                        int length = (int)Math.Min(16 << 20, size - offset);
                        byte[] data = ReadProcess(handle, baseAddress + offset, length);
                        if (data != null)
                        {
                            byte[] blob = new byte[overlap.Length + data.Length];
                            Array.Copy(overlap, blob, overlap.Length);
                            Array.Copy(data, 0, blob, overlap.Length, data.Length);
                            int start = 0;
                            while (true)
                            {
                                int index = IndexOf(blob, Il2CppMagic, start);
                                if (index < 0)
                                    break;
                                candidates.Add(baseAddress + offset - overlap.Length + index);
                                start = index + 1;
                            }
                            int keep = Math.Min(3, blob.Length);
                            overlap = new byte[keep];
                            Array.Copy(blob, blob.Length - keep, overlap, 0, keep);
                        }
                        offset += length;
                    }
                }
                long next = baseAddress + size;
                if (next <= baseAddress)
                    break;
                address = next;
            }

            Console.WriteLine($"Metadata candidates in memory: {candidates.Count}.");
            long bestAddress = -1;
            int bestTotal = 0;
            (int, int) bestScore = (int.MaxValue, int.MaxValue);
            foreach (long candidate in candidates)
            {
                byte[] head = ReadProcess(handle, candidate, 1024);
                if (!MetadataTotal(head, out int total, out int version))
                    continue;
                var score = (version == 31 ? 0 : 1, Math.Abs(total - 20_112_408));
                if (score.CompareTo(bestScore) < 0)
                {
                    bestScore = score;
                    bestAddress = candidate;
                    bestTotal = total;
                }
            }
            if (bestAddress < 0)
                return null;

            using var memory = new MemoryStream();
            int done = 0;
            while (done < bestTotal)
            {
                int length = Math.Min(16 << 20, bestTotal - done);
                byte[] data = ReadProcess(handle, bestAddress + done, length);
                if (data == null)
                    return null;
                memory.Write(data, 0, data.Length);
                done += data.Length;
            }
            byte[] result = memory.ToArray();
            if (result.Length > bestTotal)
                Array.Resize(ref result, bestTotal);
            return result;
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    private static int IndexOf(byte[] data, byte[] pattern, int start)
    {
        for (int i = start; i <= data.Length - pattern.Length; i++)
        {
            bool match = true;
            for (int j = 0; j < pattern.Length; j++)
            {
                if (data[i + j] != pattern[j])
                {
                    match = false;
                    break;
                }
            }
            if (match)
                return i;
        }
        return -1;
    }
}
