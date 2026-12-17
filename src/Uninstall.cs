// UnWinRepair - uninstaller for WinRepair.
// Compiled with csc.exe (no runtime download). Handles UAC elevation,
// stops any running WinRepair, removes the desktop shortcut, deletes the
// Program Files install folder, and deletes every user's %APPDATA%\.WinRepair
// settings folder. Optional flag --keep-config preserves settings.
using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Security.Principal;

namespace UnWinRepair
{
    internal static class Program
    {
        private static bool _keepConfig = false;

        [STAThread]
        private static void Main(string[] args)
        {
            foreach (string a in args)
            {
                if (string.Equals(a, "--keep-config", StringComparison.OrdinalIgnoreCase))
                    _keepConfig = true;
            }

            // Require admin rights (UAC prompt at launch) - uninstalling from
            // Program Files needs elevation.
            if (!IsRunAsAdmin())
            {
                try
                {
                    RestartAsAdmin();
                }
                catch (Exception ex)
                {
                    Console.WriteLine("ERROR: elevation was declined or failed: " + ex.Message);
                    Console.WriteLine("Run UnWinRepair.exe as administrator to uninstall.");
                    Pause();
                    Environment.Exit(2);
                }
                return;
            }

            Console.Title = "UnWinRepair";
            Console.WriteLine("UnWinRepair v1.1.0.0");
            Console.WriteLine("=====================");
            Console.WriteLine();

            // Confirmation - don't delete anything by accident.
            // The --yes flag skips the prompt (used by tests and silent uninstalls).
            bool assumeYes = false;
            foreach (string a in args)
            {
                if (string.Equals(a, "--yes", StringComparison.OrdinalIgnoreCase))
                    assumeYes = true;
            }
            if (!assumeYes)
            {
                Console.WriteLine(_keepConfig
                    ? "This will remove WinRepair but KEEP your settings."
                    : "This will remove WinRepair and its files.");
                Console.Write("Continue? [Y/N]: ");
                string answer = Console.ReadLine();
                if (!string.Equals(answer, "Y", StringComparison.OrdinalIgnoreCase) &&
                    !string.Equals(answer, "Yes", StringComparison.OrdinalIgnoreCase))
                {
                    Console.WriteLine("Uninstall cancelled.");
                    return;
                }
            }
            Console.WriteLine();

            int failures = 0;

            // 1. Stop any running WinRepair so its files unlock.
            failures += Step("Stop running WinRepair", StopWinRepair);

            // 2. Remove the desktop shortcut (all user profiles).
            failures += Step("Remove desktop shortcut", RemoveDesktopShortcut);

            // 3. Delete the Program Files install folder (both PF roots).
            failures += Step("Remove program files", RemoveProgramFiles);

            // 4. Delete per-user settings folders, unless --keep-config.
            // An elevated process can see every profile, so scan the Users
            // folder directly; the loop still runs best-effort regardless.
            if (_keepConfig)
            {
                Console.WriteLine("[KEEP] User settings folders left in place (--keep-config).");
            }
            else
            {
                failures += Step("Remove user settings", RemoveUserConfigFolders);
            }

            Console.WriteLine();
            Console.WriteLine("=====================");
            if (failures == 0)
            {
                Console.WriteLine("WinRepair has been uninstalled.");
            }
            else
            {
                Console.WriteLine("Uninstall finished with " + failures + " step(s) that could not");
                Console.WriteLine("complete. Check the lines marked [FAIL] above.");
            }
            Console.WriteLine("=====================");
            Pause();
            Environment.Exit(failures == 0 ? 0 : 1);
        }

        private static int Step(string label, Action action)
        {
            try
            {
                action();
                Console.WriteLine("[ OK ] " + label);
                return 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[FAIL] " + label + ": " + ex.Message);
                return 1;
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

        private static void StopWinRepair()
        {
            var procs = Process.GetProcessesByName("WinRepair");
            foreach (Process p in procs)
            {
                try { p.Kill(); p.WaitForExit(5000); }
                catch { /* already gone */ }
            }
        }

        private static void RemoveDesktopShortcut()
        {
            // When elevated, the process runs as the machine's admin account,
            // so Environment.GetFolderPath(ApplicationData) points at the
            // admin profile, not the interactive user's. Scan every profile's
            // Desktop directly, and also the current user's.
            string[] roots = new string[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "WinRepair.lnk"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "Public", "WinRepair.lnk")
            };

            // Scan C:\Users\*\Desktop for any WinRepair.lnk
            string usersDir = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
            if (Directory.Exists(usersDir))
            {
                foreach (string userDir in Directory.GetDirectories(usersDir))
                {
                    try
                    {
                        string lnk = Path.Combine(userDir, "Desktop", "WinRepair.lnk");
                        if (File.Exists(lnk)) File.Delete(lnk);

                        string pubLnk = Path.Combine(userDir, "Desktop", "Public", "WinRepair.lnk");
                        if (File.Exists(pubLnk)) File.Delete(pubLnk);
                    }
                    catch { /* best effort per-user */ }
                }
            }

            // Also try the current user's desktop
            foreach (string root in roots)
            {
                try
                {
                    if (File.Exists(root)) File.Delete(root);
                }
                catch { /* best effort */ }
            }
        }

        private static void RemoveProgramFiles()
        {
            bool removedAny = false;
            string[] roots = new string[]
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
            };
            foreach (string root in roots)
            {
                string dir = Path.Combine(root, "WinRepair");
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, true);
                    removedAny = true;
                }
            }
            if (!removedAny)
            {
                Console.WriteLine("       (no Program Files\\WinRepair folder found)");
            }
        }

        private static void RemoveUserConfigFolders()
        {
            // When elevated, the process runs as the machine's admin account,
            // so Environment.GetFolderPath(ApplicationData) points at the
            // admin profile, not the interactive user's. Scan every profile's
            // AppData\Roaming directly, and also the current one.
            string[] roots = new string[]
            {
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), ".WinRepair"),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "..", ".WinRepair")
            };

            // Scan C:\Users\* for any .WinRepair folder
            string usersDir = Path.GetDirectoryName(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
            if (Directory.Exists(usersDir))
            {
                foreach (string userDir in Directory.GetDirectories(usersDir))
                {
                    try
                    {
                        string configDir = Path.Combine(userDir, "AppData", "Roaming", ".WinRepair");
                        if (Directory.Exists(configDir))
                        {
                            Directory.Delete(configDir, true);
                        }
                    }
                    catch { /* best effort per-user */ }
                }
            }

            // Also try the current user's profile
            foreach (string root in roots)
            {
                try
                {
                    if (Directory.Exists(root))
                    {
                        Directory.Delete(root, true);
                    }
                }
                catch { /* best effort */ }
            }
        }

        private static void Pause()
        {
            // Never block on a console that has no interactive input
            // (elevated relaunch, redirected stdin, unattended runs).
            try
            {
                if (!Console.IsInputRedirected)
                {
                    Console.WriteLine();
                    Console.Write("Press any key to continue...");
                    Console.ReadKey();
                }
            }
            catch { /* headless: skip the prompt */ }
        }
    }
}