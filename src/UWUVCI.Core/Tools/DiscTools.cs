using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Microsoft.Extensions.Logging;
using nfs2iso2nfs;
using UWUVCI_AIO_WPF.Helpers;

namespace UWUVCI.Core.Tools
{
    /// <summary>In-process replacements for nfs2iso2nfs.exe and the NKit ConvertToISO / ConvertToNKit executables.</summary>
    public static class DiscTools
    {
        public sealed class NfsOptions
        {
            public bool Homebrew, Passthrough, Horizontal, Wiimote, InstantCC, NoCC, LRPatch;
        }

        /// <summary>
        /// Turns content/game.iso of the working base into the hif_*.nfs files the Wii VC wrapper boots, and patches fw.img.
        /// Equivalent to running "nfs2iso2nfs.exe -enc ... -iso game.iso" inside the content folder.
        /// </summary>
        public static void IsoToNfs(string contentDirectory, NfsOptions options)
        {
            options ??= new NfsOptions();
            if (options.LRPatch && (options.Horizontal || options.Wiimote))
                throw new ArgumentException("Cannot combine Classic Controller L/R patching with Wii Remote emulation.");

            string codeDirectory = Path.Combine(Path.GetDirectoryName(contentDirectory.TrimEnd(Path.DirectorySeparatorChar)), "code");
            string key = Path.Combine(codeDirectory, "htk.bin");
            string fwImage = Path.Combine(codeDirectory, "fw.img");
            if (!File.Exists(key))
                throw new FileNotFoundException("The base is missing code/htk.bin, it can't be used for Wii/GameCube injects.");
            if (!File.Exists(fwImage))
                throw new FileNotFoundException("The base is missing code/fw.img, it can't be used for Wii/GameCube injects.");

            // The library reads and writes its intermediate files relative to the current directory.
            string previous = Directory.GetCurrentDirectory();
            TextWriter console = Console.Out;
            Directory.SetCurrentDirectory(contentDirectory);
            try
            {
                var config = new PackConfiguration
                {
                    IsEncrypted = true,
                    KeyFilePath = key,
                    FwImageFilePath = fwImage,
                    IsoFilePath = Path.Combine(contentDirectory, "game.iso"),
                    NfsDirectory = contentDirectory,
                    OutputDirectory = contentDirectory,
                    KeepLegit = true,
                };
                var pack = new Pack(config, new LogAdapter());

                // Disable nfs2iso2nfs.dll's built-in fw.img patcher: it has offset bugs (fakesign writes at +4
                // instead of +1, MEMPROT writes at +0 instead of +6, InstantCC/NoCC omit Seek, and Nintendont 3
                // scans the whole file for 00 00 00 02). Patch fw.img ourselves from the untouched original bytes.
                object patch = typeof(Pack).GetField("_patch", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(pack);
                if (patch == null)
                    throw new InvalidOperationException("nfs2iso2nfs.dll has an unexpected layout (no patcher found).");
                void Set(string property, bool value) => patch.GetType().GetProperty(property).SetValue(patch, value);
                Set("KeepLegit", true);
                Set("MapShoulderToTrigger", false);
                Set("HorizWiimote", false);
                Set("VertWiimote", false);
                Set("Homebrew", false);
                Set("PassThrough", false);
                Set("InstantCC", false);
                Set("NoCC", false);

                // It also builds its output folder as Combine(cwd, "\"), which is the root of the disk anywhere but Windows.
                object nfs = typeof(Pack).GetField("_nfs", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(pack);
                PropertyInfo outputDirectory = nfs?.GetType().GetProperty("NfsOutputDirectory");
                if (outputDirectory == null)
                    throw new InvalidOperationException("nfs2iso2nfs.dll has an unexpected layout (no output folder found).");
                outputDirectory.SetValue(nfs, contentDirectory);

                byte[] originalFw = File.ReadAllBytes(fwImage);
                Console.SetOut(TextWriter.Null);
                pack.ConvertAsync().GetAwaiter().GetResult();

                File.WriteAllBytes(fwImage, PatchFirmware(originalFw, options));
            }
            finally
            {
                Console.SetOut(console);
                Directory.SetCurrentDirectory(previous);
            }

            if (!File.Exists(Path.Combine(contentDirectory, "hif_000000.nfs")))
                throw new Exception("WII: An error occured while converting the ISO to NFS");
        }

        private static bool MatchesAt(byte[] data, int offset, byte[] pattern)
        {
            if (offset < 0 || offset + pattern.Length > data.Length)
                return false;
            for (int i = 0; i < pattern.Length; i++)
                if (data[offset + i] != pattern[i])
                    return false;
            return true;
        }

        private static void ApplyFwPatch(byte[] data, byte[] pattern, byte[] patch, int patchOffset = 0)
        {
            int end = data.Length - pattern.Length;
            for (int offset = 0; offset <= end; offset++)
            {
                if (!MatchesAt(data, offset, pattern))
                    continue;
                int at = offset + patchOffset;
                if (at < 0 || at + patch.Length > data.Length)
                    throw new InvalidOperationException($"fw.img patch out of range at 0x{at:X} (pattern offset 0x{offset:X}).");
                Buffer.BlockCopy(patch, 0, data, at, patch.Length);
            }
        }

        /// <summary>
        /// Applies the FIX94/nfs2iso2nfs fw.img patch set to a clean base image, matching upstream
        /// nfs2iso2nfs semantics and avoiding the offset bugs in nfs2iso2nfs.dll.
        /// </summary>
        public static byte[] PatchFirmware(byte[] original, NfsOptions options)
        {
            if (original == null)
                throw new ArgumentNullException(nameof(original));
            options ??= new NfsOptions();

            byte[] data = (byte[])original.Clone();
            int fake = 0;
            // Fakesign (DontKeepLegit): patch byte +1 of both patterns from 0x07 to 0x00 (movs r0, #7 -> movs r0, #0).
            foreach (byte[] pattern in new[]
            {
                new byte[] { 0x20, 0x07, 0x23, 0xA2 },
                new byte[] { 0x20, 0x07, 0x4B, 0x0B },
            })
            {
                for (int offset = 0; offset <= data.Length - pattern.Length; offset++)
                {
                    if (!MatchesAt(data, offset, pattern))
                        continue;
                    data[offset + 1] = 0x00;
                    fake++;
                }
            }
            Logger.Log($"fw.img: fakesign patches applied: {fake}");
            if (fake == 0)
                Logger.Log("fw.img: warning: no fakesign pattern found to patch");

            if (options.LRPatch)
            {
                (byte[] pattern, byte[] patch)[] lrPatches =
                {
                    (new byte[] { 0x40, 0x05, 0x46, 0xA9 }, new byte[] { 0x26, 0x80, 0x40, 0x06 }),
                    (new byte[] { 0x1C, 0x05, 0x40, 0x35 }, new byte[] { 0x25, 0x40, 0x40, 0x05 }),
                    (new byte[] { 0x23, 0x7F, 0x1C, 0x02 }, new byte[] { 0x46, 0xB1, 0x23, 0x20, 0x40, 0x03 }),
                    (new byte[] { 0x46, 0x53, 0x42, 0x18 }, new byte[] { 0x23, 0x10, 0x40, 0x03 }),
                    (new byte[] { 0x1C, 0x05, 0x80, 0x22 }, new byte[] { 0x25, 0x40, 0x80, 0x22, 0x40, 0x05 }),
                };
                for (int offset = 0; offset <= data.Length - 4; offset++)
                {
                    foreach (var (pattern, patch) in lrPatches)
                    {
                        if (!MatchesAt(data, offset, pattern))
                            continue;
                        if (offset + patch.Length > data.Length)
                            throw new InvalidOperationException($"fw.img LRPatch out of range at 0x{offset:X}.");
                        Buffer.BlockCopy(patch, 0, data, offset, patch.Length);
                        break;
                    }
                }
            }

            if (options.Horizontal || options.Wiimote)
            {
                ApplyFwPatch(data, new byte[] { 0x16, 0x13, 0x1C, 0x02, 0x40, 0x9A, 0x1C, 0x13 }, new byte[] { 0x23, 0x00 });
            }

            if (options.Horizontal)
            {
                byte[] pattern = { 0x4A, 0x71, 0x42, 0x13, 0xD0, 0xD2, 0x9B, 0x00 };
                int[] offsets = { 0x07, 0x0F, 0x1D, 0x2B, 0x65, 0x75, 0x85, 0x95 };
                byte[] values = { 0x02, 0x03, 0x01, 0x00, 0x07, 0x06, 0x04, 0x05 };
                for (int offset = 0; offset <= data.Length - pattern.Length; offset++)
                {
                    if (!MatchesAt(data, offset, pattern))
                        continue;
                    for (int i = 0; i < offsets.Length; i++)
                        if (offset + offsets[i] < data.Length)
                            data[offset + offsets[i]] = values[i];
                }
            }

            if (options.Homebrew)
            {
                // Disable AHBPROT
                ApplyFwPatch(data, new byte[] { 0xD0, 0x0B, 0x23, 0x08, 0x43, 0x13, 0x60, 0x0B }, new byte[] { 0x46, 0xC0 });
                // Disable MEMPROT
                ApplyFwPatch(data, new byte[] { 0x01, 0x94, 0xB5, 0x00, 0x4B, 0x08, 0x22, 0x01 }, new byte[] { 0x22, 0x00 }, 6);
                // Nintendont 1
                ApplyFwPatch(data, new byte[] { 0xB0, 0xBA, 0x1C, 0x0F },
                    new byte[] { 0xE5, 0x9F, 0x10, 0x04, 0xE5, 0x91, 0x00, 0x00, 0xE1, 0x2F, 0xFF, 0x10, 0x12, 0xFF, 0xFF, 0xE0 }, -12);
                // Nintendont 2
                ApplyFwPatch(data, new byte[] { 0x68, 0x4B, 0x2B, 0x06 },
                    new byte[] { 0x49, 0x01, 0x47, 0x88, 0x46, 0xC0, 0xE0, 0x01, 0x12, 0xFF, 0xFE, 0x00, 0x22, 0x00, 0x23, 0x01, 0x46, 0xC0, 0x46, 0xC0 });
                // Nintendont 3
                byte[] nint3a = { 0x0D, 0x80, 0x00, 0x00, 0x0D, 0x80, 0x00, 0x00 };
                byte[] nint3b = { 0x00, 0x00, 0x00, 0x02 };
                byte[] nint3patch = { 0x00, 0x00, 0x00, 0x03 };
                for (int offset = 0; offset <= data.Length - nint3a.Length; offset++)
                {
                    if (MatchesAt(data, offset, nint3a) && MatchesAt(data, offset + 0x10, nint3b))
                        Buffer.BlockCopy(nint3patch, 0, data, offset + 0x10, 4);
                }
            }

            if (options.Passthrough)
            {
                ApplyFwPatch(data, new byte[] { 0x20, 0x4B, 0x01, 0x68, 0x18, 0x47, 0x70, 0x00 }, new byte[] { 0x20, 0x00 }, 3);
                ApplyFwPatch(data, new byte[] { 0x28, 0x00, 0xD0, 0x03, 0x49, 0x02, 0x22, 0x09 },
                    new byte[] { 0xF0, 0x04, 0xFF, 0x21, 0x48, 0x02, 0x21, 0x09, 0xF0, 0x04, 0xFE, 0xF9 });
                ApplyFwPatch(data, new byte[] { 0xF0, 0x01, 0xFA, 0xB9 }, new byte[] { 0xF7, 0xFC, 0xFB, 0x95 });
            }

            if (options.InstantCC)
            {
                ApplyFwPatch(data, new byte[] { 0x78, 0x93, 0x21, 0x10, 0x2B, 0x02, 0xD1, 0xB7 },
                    new byte[] { 0x78, 0x93, 0x21, 0x10, 0x2B, 0x02, 0x46, 0xC0 });
            }

            if (options.NoCC)
            {
                ApplyFwPatch(data, new byte[] { 0x78, 0x93, 0x21, 0x10, 0x2B, 0x02, 0xD1, 0xB7 },
                    new byte[] { 0x78, 0x93, 0x21, 0x10, 0x2B, 0x02, 0xE0, 0xB7 });
            }

            return data;
        }

        private sealed class LogAdapter : ILogger<Pack>
        {
            public IDisposable BeginScope<TState>(TState state) => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
                => Logger.Log("nfs2iso2nfs: " + formatter(state, exception));
        }

        // ---- NKit ---------------------------------------------------------------------------------------------------

        private static Assembly nkit;

        private static Assembly LoadNKit()
        {
            if (nkit != null)
                return nkit;

            string dll = Path.Combine(AppPaths.Tools, "NKit.dll");
            string configPath = dll + ".config";
            if (!File.Exists(dll) || !File.Exists(configPath))
                throw new FileNotFoundException("NKit.dll is missing from the tools folder.");

            // NKit writes next to the running program by default ("%exe"), which is inside the read-only app bundle.
            // Point its working path at the tools folder instead; that is also where the Windows app picks the output up.
            string config = File.ReadAllText(configPath);
            string wanted = $"<add key=\"Path\" value=\"{AppPaths.Tools.Replace("&", "&amp;")}{Path.DirectorySeparatorChar}\"/>";
            string patched = System.Text.RegularExpressions.Regex.Replace(config, "<add key=\"Path\" value=\"[^\"]*\"\\s*/>", wanted.Replace("$", "$$"));
            if (patched != config)
                File.WriteAllText(configPath, patched);

            MakeAnyCpu(dll);
            MakeAnyCpu(Path.Combine(AppPaths.Tools, "SharpCompress.dll"));

            AppDomain.CurrentDomain.AssemblyResolve += (sender, args) =>
            {
                string candidate = Path.Combine(AppPaths.Tools, new AssemblyName(args.Name).Name + ".dll");
                return File.Exists(candidate) ? Assembly.LoadFrom(candidate) : null;
            };
            return nkit = Assembly.LoadFrom(dll);
        }

        private static void OnNKitMessage(object sender, EventArgs e)
        {
            string message = e.GetType().GetProperty("Message")?.GetValue(e) as string;
            if (!string.IsNullOrWhiteSpace(message))
                Logger.Log("NKit: " + message);
        }

        /// <summary>
        /// NKit is pure IL but flagged "32-bit only", which no 64-bit runtime will load. Clears that flag in place.
        /// </summary>
        private static void MakeAnyCpu(string assemblyPath)
        {
            if (!File.Exists(assemblyPath))
                return;
            byte[] pe = File.ReadAllBytes(assemblyPath);
            try
            {
                int peHeader = BitConverter.ToInt32(pe, 0x3C);
                int optional = peHeader + 24;
                bool pe32Plus = BitConverter.ToUInt16(pe, optional) == 0x20B;
                int cliDirectory = optional + (pe32Plus ? 112 : 96) + 14 * 8;
                uint cliRva = BitConverter.ToUInt32(pe, cliDirectory);
                if (cliRva == 0)
                    return;

                int sections = BitConverter.ToUInt16(pe, peHeader + 6);
                int sectionTable = optional + BitConverter.ToUInt16(pe, peHeader + 20);
                for (int i = 0; i < sections; i++)
                {
                    int s = sectionTable + i * 40;
                    uint virtualSize = BitConverter.ToUInt32(pe, s + 8), virtualAddress = BitConverter.ToUInt32(pe, s + 12), rawPointer = BitConverter.ToUInt32(pe, s + 20);
                    if (cliRva < virtualAddress || cliRva >= virtualAddress + Math.Max(virtualSize, 1))
                        continue;

                    int flagsOffset = (int)(cliRva - virtualAddress + rawPointer) + 16;
                    uint flags = BitConverter.ToUInt32(pe, flagsOffset);
                    const uint ILOnly = 1, Required32Bit = 2, Preferred32Bit = 0x20000;
                    if ((flags & ILOnly) != 0 && (flags & (Required32Bit | Preferred32Bit)) != 0)
                    {
                        BitConverter.GetBytes(flags & ~(Required32Bit | Preferred32Bit)).CopyTo(pe, flagsOffset);
                        File.WriteAllBytes(assemblyPath, pe);
                        Logger.Log($"Cleared the 32-bit flag of {Path.GetFileName(assemblyPath)}");
                    }
                    return;
                }
            }
            catch (Exception ex)
            {
                Logger.Log($"Could not inspect {assemblyPath}: {ex.Message}");
            }
        }

        /// <summary>
        /// Converts a GameCube/Wii image with NKit and returns the path of the produced file (in the tools folder).
        /// </summary>
        public static string NKitConvert(string sourcePath, bool toIso)
        {
            Assembly assembly = LoadNKit();
            foreach (string stale in Directory.GetFiles(AppPaths.Tools, "out*.iso"))
                File.Delete(stale);

            Type sourceFiles = assembly.GetType("Nanook.NKit.SourceFiles", true);
            Type converterType = assembly.GetType("Nanook.NKit.Converter", true);
            var scanned = (Array)sourceFiles.GetMethod("Scan", new[] { typeof(string[]), typeof(bool) })
                .Invoke(null, new object[] { new[] { sourcePath }, false });
            if (scanned.Length == 0)
                throw new Exception("nkit");

            object converter = Activator.CreateInstance(converterType, scanned.GetValue(0), true);
            EventInfo logEvent = converterType.GetEvent("LogMessage");
            if (logEvent != null)
                logEvent.AddEventHandler(converter, Delegate.CreateDelegate(logEvent.EventHandlerType,
                    typeof(DiscTools).GetMethod(nameof(OnNKitMessage), BindingFlags.Static | BindingFlags.NonPublic)));
            try
            {
                converterType.GetMethod(toIso ? "ConvertToIso" : "ConvertToNkit", Type.EmptyTypes).Invoke(converter, null);
            }
            catch (TargetInvocationException ex)
            {
                Logger.Log($"NKit failed: {ex.InnerException?.Message ?? ex.Message}");
                throw new Exception("nkit");
            }
            finally
            {
                (converter as IDisposable)?.Dispose();
            }

            string result = Directory.GetFiles(AppPaths.Tools, "out*.iso").OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault();
            if (result == null)
                throw new Exception("nkit");
            return result;
        }
    }
}
