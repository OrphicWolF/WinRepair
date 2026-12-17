// WinRepair-Setup - professional installer for WinRepair.
// Compiled with csc.exe (no runtime download). Handles UAC elevation,
// compiles the main app on the user's machine, installs to Program Files,
// creates a desktop shortcut, and ensures the per-user config folder exists.
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Principal;

namespace WinRepairSetup
{
    internal static class Program
    {
        [STAThread]
        private static void Main()
        {
            // Require admin rights (UAC prompt at launch).
            if (!IsRunAsAdmin())
            {
                RestartAsAdmin();
                return;
            }

            Console.Title = "WinRepair Setup";
            Console.WriteLine("WinRepair Setup v1.7.0.0");
            Console.WriteLine("==========================");
            Console.WriteLine();

            try
            {
                // Find the C# compiler that ships with Windows.
                string csc = FindCsc();
                if (csc == null)
                {
                    Console.WriteLine("ERROR: csc.exe was not found. WinRepair needs the .NET");
                    Console.WriteLine("Framework 4.x compiler that ships with Windows. If this is");
                    Console.WriteLine("a very old or stripped-down Windows install, install .NET");
                    Console.WriteLine("Framework 4.8 and run Setup again.");
                    Pause();
                    Environment.Exit(1);
                }

                Console.WriteLine("Compiler: " + csc);
                Console.WriteLine();

                // Compile the main app on the user's machine.
                Console.WriteLine("Compiling WinRepair...");
                string exePath = Path.Combine(Path.GetTempPath(), "WinRepair.exe");
                string srcDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "src");
                string programCs = Path.Combine(srcDir, "Program.cs");
                string assemblyInfoCs = Path.Combine(srcDir, "AssemblyInfo.cs");
                string manifest = Path.Combine(srcDir, "app.manifest");

                var psi = new ProcessStartInfo
                {
                    FileName = csc,
                    Arguments = "/nologo /target:winexe /platform:anycpu /out:\"{0}\" /win32manifest:\"{1}\" /reference:System.dll /reference:System.Core.dll /reference:System.Windows.Forms.dll /reference:System.Drawing.dll \"{2}\" \"{3}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                psi.Arguments = string.Format(psi.Arguments, exePath, manifest, programCs, assemblyInfoCs);

                using (var proc = Process.Start(psi))
                {
                    proc.WaitForExit();
                    if (proc.ExitCode != 0)
                    {
                        Console.WriteLine("SETUP FAILED - the compiler reported errors:");
                        Console.WriteLine(proc.StandardOutput.ReadToEnd());
                        Console.WriteLine(proc.StandardError.ReadToEnd());
                        Pause();
                        Environment.Exit(1);
                    }
                }

                Console.WriteLine("Compiled successfully.");
                Console.WriteLine();

                // Decide where the program lives.
                string installDir = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
                installDir = Path.Combine(installDir, "WinRepair");
                if (!Directory.Exists(Path.GetDirectoryName(installDir)))
                {
                    installDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "WinRepair");
                }

                Console.WriteLine("Installing to: " + installDir);
                Directory.CreateDirectory(installDir);

                // Copy the compiled exe.
                string destExe = Path.Combine(installDir, "WinRepair.exe");
                File.Copy(exePath, destExe, true);
                File.Delete(exePath);

                // Copy helper scripts and docs if they exist.
                string baseDir = AppDomain.CurrentDomain.BaseDirectory;
                CopyIfExists(Path.Combine(baseDir, "..", "Run_WinRepair.cmd"), Path.Combine(installDir, "Run_WinRepair.cmd"));
                CopyIfExists(Path.Combine(baseDir, "..", "README.txt"), Path.Combine(installDir, "README.txt"));

                // Ensure each user's settings folder exists.
                EnsureUserConfigFolders();

                // Create desktop shortcut for the signed-in user.
                CreateDesktopShortcut(destExe);

                Console.WriteLine();
                Console.WriteLine("==========================");
                Console.WriteLine("WinRepair installed successfully!");
                Console.WriteLine("  Program : " + destExe);
                Console.WriteLine("  Settings: %APPDATA%\\.WinRepair\\  (per user)");
                Console.WriteLine("  A desktop shortcut was created.");
                Console.WriteLine("==========================");
                Pause();
            }
            catch (Exception ex)
            {
                Console.WriteLine("SETUP FAILED: " + ex.Message);
                Pause();
                Environment.Exit(1);
            }
        }

        private static bool IsRunAsAdmin()
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                WindowsPrincipal principal = new WindowsPrincipal(identity);
                return principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        private static void RestartAsAdmin()
        {
            var psi = new ProcessStartInfo
            {
                FileName = Assembly.GetExecutingAssembly().Location,
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi);
        }

        private static string FindCsc()
        {
            string windir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            string csc64 = Path.Combine(windir, @"Microsoft.NET\Framework64\v4.0.30319\csc.exe");
            if (File.Exists(csc64)) return csc64;

            string csc32 = Path.Combine(windir, @"Microsoft.NET\Framework\v4.0.30319\csc.exe");
            if (File.Exists(csc32)) return csc32;

            return null;
        }

        private static void CopyIfExists(string src, string dst)
        {
            try
            {
                if (File.Exists(src))
                {
                    File.Copy(src, dst, true);
                }
            }
            catch
            {
                // Best effort; don't fail the whole setup over a missing helper.
            }
        }

        private static void EnsureUserConfigFolders()
        {
            try
            {
                string usersDir = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
                foreach (string userDir in Directory.GetDirectories(usersDir))
                {
                    string appData = Path.Combine(userDir, "AppData", "Roaming");
                    if (Directory.Exists(appData))
                    {
                        string configDir = Path.Combine(appData, ".WinRepair");
                        Directory.CreateDirectory(configDir);
                    }
                }
            }
            catch
            {
                // Best effort; the app creates it on first run anyway.
            }
        }

        private static void CreateDesktopShortcut(string targetExe)
        {
            try
            {
                string desktop = Environment.GetFolderPath(Environment.SpecialFolder.Desktop);
                string shortcutPath = Path.Combine(desktop, "WinRepair.lnk");

                // Use WScript.Shell COM to create the shortcut.
                Type shellType = Type.GetTypeFromProgID("WScript.Shell");
                object shell = Activator.CreateInstance(shellType);
                object shortcut = shellType.InvokeMember("CreateShortcut",
                    BindingFlags.InvokeMethod, null, shell, new object[] { shortcutPath });

                shortcut.GetType().InvokeMember("TargetPath", System.Reflection.BindingFlags.SetProperty, null, shortcut, new object[] { targetExe });
                shortcut.GetType().InvokeMember("Save", System.Reflection.BindingFlags.InvokeMethod, null, shortcut, null);

                System.Runtime.InteropServices.Marshal.ReleaseComObject(shell);
            }
            catch
            {
                // Best effort; user can create the shortcut manually.
            }
        }

        private static void Pause()
        {
            Console.WriteLine();
            Console.Write("Press any key to continue...");
            Console.ReadKey();
        }
    }
}