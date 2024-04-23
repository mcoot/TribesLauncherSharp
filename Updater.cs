using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;

namespace TribesLauncherSharp
{

    public class ProgressArgs
    {
        public long Amount { get; }
        public long Total { get; }

        public ProgressArgs(long amount, long total)
        {
            Amount = amount;
            Total = total;
        }

        public double ProgressProportion
        {
            get
            {
                return (Convert.ToDouble(Amount)) / (Convert.ToDouble(Total));
            }
        }
    }

    sealed class ResumableDownload
    {
        private string address;
        private Stream outStream;
        private int chunkSize;

        private long bytesSoFar;
        private long contentLength;

        private bool isRunning = false;

        public bool Completed { get { return bytesSoFar == contentLength; } }

        public event EventHandler<ProgressArgs> DownloadProgressChanged;

        public ResumableDownload(string address, Stream outStream, int chunkSize = 4096)
        {
            this.address = address;
            this.outStream = outStream;
            this.chunkSize = chunkSize;

            this.isRunning = false;
            this.bytesSoFar = 0;
            this.contentLength = GetContentLength(this.address);
        }

        private long GetContentLength(string addr)
        {
            var req = WebRequest.CreateHttp(addr);
            req.Proxy = GlobalProxySelection.GetEmptyWebProxy();
            req.Method = HttpMethod.Head.Method;

            using (var resp = req.GetResponse())
            {
                return resp.ContentLength;
            }
        }

        // Task returns true if the download finished, false if it was paused
        private async Task<bool> StartDownloadAt(long rangeStart)
        {
            var didFinish = false;

            // Start downloading from our resume point (0 for the start)
            var req = WebRequest.CreateHttp(address);
            req.Proxy = GlobalProxySelection.GetEmptyWebProxy();
            req.Method = HttpMethod.Get.Method;
            req.AddRange(rangeStart);
            
            using (var resp = await req.GetResponseAsync())
            {
                using (var inStream = resp.GetResponseStream())
                {
                    // DL for as long as we don't pause
                    while (isRunning)
                    {
                        var curChunk = new byte[chunkSize];
                        var bytesRead = await inStream.ReadAsync(curChunk, 0, chunkSize);

                        if (bytesRead == 0)
                        {
                            // Finished
                            didFinish = true;
                            break;
                        }

                        await outStream.WriteAsync(curChunk, 0, bytesRead);
                        bytesSoFar += bytesRead;
                        DownloadProgressChanged?.Invoke(this, new ProgressArgs(bytesSoFar, contentLength));
                    }
                    await outStream.FlushAsync();
                }
            }

            return didFinish;
        }

        public Task<bool> StartOrResumeDownload()
        {
            isRunning = true;
            return StartDownloadAt(bytesSoFar);
        }

        public void PauseDownload()
        {
            isRunning = false;
        }
    }

    sealed class RemoteObjectManager
    {
        private static RemoteObjectManager _instance;
        public static RemoteObjectManager Instance { get
            {
                if (_instance is null)
                {
                    _instance = new RemoteObjectManager();
                }
                return _instance;
            } 
        }

        public event EventHandler<ProgressArgs> DownloadProgressChanged;

        private static readonly string baseUrl = "https://client.update.tamods.org";


        public RemoteObjectManager()
        {}

        // Pausing not supported for DL to string
        public static string DownloadObjectAsString(string key)
        {
            using (var outStream = new MemoryStream())
            {
                var dl = new ResumableDownload($"{baseUrl}/{key}", outStream);
                // Download synchronously
                Task.Run(() => dl.StartOrResumeDownload()).GetAwaiter().GetResult();
                return Encoding.UTF8.GetString(outStream.GetBuffer(), 0, (int)outStream.Length);
            }
        }

        public async Task DownloadObjectToFile(string key, string filePath)
        {
            using (var outStream = new FileStream(filePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            {
                var dl = new ResumableDownload($"{baseUrl}/{key}", outStream);
                dl.DownloadProgressChanged += ResumableDownload_DownloadProgressChanged;
                await dl.StartOrResumeDownload();
            }
        }

        private void ResumableDownload_DownloadProgressChanged(object sender, ProgressArgs e)
        {
            DownloadProgressChanged?.Invoke(sender, e);
        }
    }
    
    class Updater
    {
        public enum UpdatePhase
        {
            NotUpdating,
            Preparing,
            Downloading,
            Extracting,
            Copying,
            Finalising
        }
        private UpdatePhase currentUpdatePhase;

        private SemaphoreSlim updateSemaphore;

        public Config.DebugConfig Debug;

        public string ConfigBasePath { get; set; }


        public Updater(string configBasePath, Config.DebugConfig debugConfig)
        {
            ConfigBasePath = configBasePath;
            updateSemaphore = new SemaphoreSlim(1, 1);
            Debug = debugConfig;
            currentUpdatePhase = UpdatePhase.NotUpdating;
        }
        
        public event EventHandler OnUpdateComplete;

        public class OnProgressTickEventArgs : EventArgs
        {

            public UpdatePhase Phase { get; set; }
            public double Proportion { get; set; }

            public OnProgressTickEventArgs(UpdatePhase phase, double proportion)
            {
                Proportion = proportion;
                Phase = phase;
            }
        }
        public event EventHandler<OnProgressTickEventArgs> OnProgressTick;
        
        public class OnUpdatePhaseChangeEventArgs : EventArgs
        {
            public UpdatePhase Phase { get; set; }

            public OnUpdatePhaseChangeEventArgs(UpdatePhase phase)
            {
                Phase = phase;
            }
        }
        public event EventHandler<OnUpdatePhaseChangeEventArgs> OnUpdatePhaseChange;

        public static bool IsUriAccessible(Uri uri)
        {
            var result = true;

            HttpWebResponse response = null;
            var request = (HttpWebRequest)WebRequest.Create(uri);
            request.Method = "HEAD";

            try
            {
                response = (HttpWebResponse)request.GetResponse();
            }
            catch (WebException)
            {
                result = false;
            }
            finally
            {
                if (response != null) response.Close();
            }

            return result;
        }

        private void UpdateInstalledPackageState(List<RemotePackage> justInstalled)
        {
            var state = InstalledPackageState.Load();
            foreach (RemotePackage installed in justInstalled) {
                state.MarkInstalled(installed.ToInstalledPackage());
            }
            state.Save();
        }

        private async Task InstallPackages(List<RemotePackage> toInstall, string tribesExePath)
        {
            try
            {
                currentUpdatePhase = UpdatePhase.Preparing;
                BroadcastUpdatePhase(currentUpdatePhase);
                if (!tribesExePath.ToLower().EndsWith(".exe"))
                {
                    throw new Exception($"Invalid tribes path {tribesExePath}");
                }

                // Exe is <basepath>/Binaries/Win32/TribesAscend.exe
                // So the directory two levels up is the base path of the install
                string tribesBasePath = Path.Combine(Path.GetDirectoryName(tribesExePath), "..", "..");

                // Clear temp directory if it exists
                if (Directory.Exists("./tmp"))
                {
                    Directory.Delete($"./tmp", true);
                }
                Directory.CreateDirectory("./tmp");

                double progressBarValue = 0;

                currentUpdatePhase = UpdatePhase.Downloading;
                BroadcastUpdatePhase(currentUpdatePhase);
                // Download compressed packages to temp folder
                List<string> archives = await DownloadPackages(toInstall, ".", (percentage) =>
                {
                    // Half the progress bar for download, then half for extract / copy
                    double pct = progressBarValue + 0.5 * percentage;
                    OnProgressTick?.Invoke(this, new OnProgressTickEventArgs(currentUpdatePhase, pct));
                });

                progressBarValue = 0.5;

                currentUpdatePhase = UpdatePhase.Extracting;
                BroadcastUpdatePhase(currentUpdatePhase);
                // Extract packages and delete the zips
                await ExtractArchives(archives, (idx, totalZips) =>
                {
                    // 25% of progress bar for extracts
                    double pct = progressBarValue + 0.25 * ((double)idx + 1) / totalZips;
                    OnProgressTick?.Invoke(this, new OnProgressTickEventArgs(currentUpdatePhase, pct));
                });

                progressBarValue = 0.75;

                currentUpdatePhase = UpdatePhase.Copying;
                BroadcastUpdatePhase(currentUpdatePhase);
                // For each package we downloaded, copy its files into the local dir / config dir / Tribes dir
                await CopyDownloadedPackages("./tmp", ".", tribesBasePath, (idx, totalPackages) =>
                {
                    // 25% of progress bar for package copy
                    double pct = progressBarValue + 0.25 * ((double)idx + 1) / totalPackages;
                    OnProgressTick?.Invoke(this, new OnProgressTickEventArgs(currentUpdatePhase, pct));
                });
                currentUpdatePhase = UpdatePhase.Finalising;
                BroadcastUpdatePhase(currentUpdatePhase);

                // Save the new installed package manifest
                UpdateInstalledPackageState(toInstall);

                // Delete temp directory
                Directory.Delete($"./tmp", true);

                currentUpdatePhase = UpdatePhase.NotUpdating;
                BroadcastUpdatePhase(currentUpdatePhase);
                // Raise finished event
                OnUpdateComplete?.Invoke(this, new EventArgs());
            } catch (Exception e)
            {
                // Reset update phase
                currentUpdatePhase = UpdatePhase.NotUpdating;
                BroadcastUpdatePhase(currentUpdatePhase);
                throw e;
            }
        }

        private string generatePackageDownloadLocation(string localPath, RemotePackage package)
        {
            string packageFileName = package.ObjectKey.Substring("package/".Length);
            return $"{localPath}/tmp/{packageFileName}";
        }

        private async Task<List<string>> DownloadPackages(List<RemotePackage> packages, string localPath, Action<double> packageDownloadProgressHandler)
        {
            var packageDownloadDetails = packages
                .Select((p, i) =>
                {
                    // Object keys are under package/
                    return new { Idx = i, ObjectKey = p.ObjectKey, DownloadLocation = generatePackageDownloadLocation(localPath, p) };
                });

            var downloadedArchives = new List<string>();
            int completedPackages = 0;
            // Event handler for download progress including progress of each package
            EventHandler<ProgressArgs> downloadHandler = (object sender, ProgressArgs e) =>
            {
                double baseCompletion = ((double)completedPackages) / packageDownloadDetails.Count();
                double nextBaseCompletion = ((double)completedPackages + 1) / packageDownloadDetails.Count();

                double completion = baseCompletion + e.ProgressProportion * (nextBaseCompletion - baseCompletion);
                packageDownloadProgressHandler?.Invoke(completion);
            };

            RemoteObjectManager.Instance.DownloadProgressChanged += downloadHandler;

            foreach (var p in packageDownloadDetails)
            {
                await RemoteObjectManager.Instance.DownloadObjectToFile(p.ObjectKey, p.DownloadLocation);
                downloadedArchives.Add(p.DownloadLocation);
                completedPackages++;
            }

            RemoteObjectManager.Instance.DownloadProgressChanged -= downloadHandler;

            return downloadedArchives;
        }

        private async Task ExtractArchives(List<string> toExtract, Action<int, int> onExtractComplete)
        {
            foreach (var a in toExtract.Select((a, i) => new { Idx = i, Archive = a }))
            {
                await Task.Run(() =>
                {
                    var dest = $"{Path.GetDirectoryName(a.Archive)}/{Path.GetFileNameWithoutExtension(a.Archive)}";
                    Directory.CreateDirectory(dest);
                    ZipFile.ExtractToDirectory(a.Archive, dest);
                    File.Delete(a.Archive);
                });
                onExtractComplete(a.Idx, toExtract.Count);
            }
        }

        private void CopyFile(string relativeFilename, string packageRoot, string localRoot, string gameBasePath)
        {
            string normalisedRelativeFilename = relativeFilename.Replace("/", "\\");

            string copyLocation;
            if (normalisedRelativeFilename.StartsWith("!CONFIG\\"))
            {
                copyLocation = $"{ConfigBasePath}\\{normalisedRelativeFilename.Replace("!CONFIG\\", "")}";
            } else if (normalisedRelativeFilename.StartsWith("!TRIBESDIR\\"))
            {
                copyLocation = $"{gameBasePath}\\{normalisedRelativeFilename.Replace("!TRIBESDIR\\", "")}";
            } else
            {
                copyLocation = $"{localRoot}\\{normalisedRelativeFilename}";
            }

            if (Debug.DisableCopyOnUpdate)
            {
                Console.WriteLine($"Copy disabled; would write file {normalisedRelativeFilename} to {copyLocation}");
            } else
            {
                // Create directory if required
                string dir = new FileInfo(copyLocation).Directory.FullName;
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);

                // Read-only more like whatever we damn well want
                if (File.Exists(copyLocation)) { 
                    File.SetAttributes(copyLocation, FileAttributes.Normal);
                }

                // Copy the file
                File.Copy($"{packageRoot}\\{normalisedRelativeFilename}", copyLocation, true);
            }
        }

        private async Task CopyDownloadedPackages(string tempRoot, string localRoot, string gameBasePath, Action<int, int> onPackageComplete)
        {
            var packageDirs = Directory.GetDirectories(tempRoot);

            foreach (var p in packageDirs.Select((d, i) => new { Idx = i, Directory = d }))
            {
                var packageRoot = Path.GetFullPath(p.Directory);
                // Recursively get every file in the current package
                foreach (var file in Directory.EnumerateFiles(p.Directory, "*", SearchOption.AllDirectories))
                {
                    await Task.Run(() =>
                    {
                        CopyFile(Path.GetFullPath(file).Remove(0, packageRoot.Length + 1), packageRoot, localRoot, gameBasePath);
                    });
                }
                onPackageComplete(p.Idx, packageDirs.Count());
            }
        }

        private void BroadcastUpdatePhase(UpdatePhase phase)
        {
            OnUpdatePhaseChange?.Invoke(this, new OnUpdatePhaseChangeEventArgs(phase));
        }

        public async Task PerformUpdate(PackageState packageState, string tribesExePath)
        {
            // TribesExePath definitely shouldn't be passed in from the UI layer as a param like this
            // but I'm retrofitting it and can't be fucked

            // Only one update or install may occur at once, if a second is attempted it will do nothing
            bool acquiredLock = await updateSemaphore.WaitAsync(0);
            if (!acquiredLock) return;

            try
            {
                List<RemotePackage> packages =
                packageState.PackagesRequiringUpdate().Select((p) => p.Remote).ToList();

                await InstallPackages(packages, tribesExePath);
            }
            finally
            {
                updateSemaphore.Release();
            }
        }

        public async Task InstallNewPackage(PackageState packageState, LocalPackage package, string tribesExePath)
        {
            // Only one update or install may occur at once, if a second is attempted it will do nothing
            bool acquiredLock = await updateSemaphore.WaitAsync(0);
            if (!acquiredLock) return;

            try
            {
                List<RemotePackage> packages = new List<RemotePackage>();
                packages.Add(package.Remote);
                // Ensure dependencies are also installed
                packages.AddRange(packageState.GetPackageDependenciesForInstall(package).Select((p) => p.Remote));
                await InstallPackages(packages, tribesExePath);
            }
            finally
            {
                updateSemaphore.Release();
            }
        }

        public bool IsUpdateInProgress() => updateSemaphore.CurrentCount == 0;

        #region Ubermenu Specific Handling
        public bool ConfigUsesUbermenu()
        {
            if (!File.Exists($"{ConfigBasePath}/config.lua"))
            {
                return false;
            }

            var configLines = File.ReadAllLines($"{ConfigBasePath}/config.lua");
            foreach (var line in configLines)
            {
                if (line.Trim() == "require(\"presets/ubermenu/preset\")" || line.Trim() == "require('presets/ubermenu/preset')")
                {
                    return true;
                }
            }

            return false;
        }

        public void SetupUbermenuPreset()
        {
            File.AppendAllLines($"{ConfigBasePath}/config.lua", new string[] {
                "",
                "require(\"presets/ubermenu/preset\")"
            });
        }

        public void BackupUbermenuConfig()
        {
            if (!File.Exists($"{ConfigBasePath}/presets/ubermenu/config/config.lua")) return;
            File.Copy($"{ConfigBasePath}/presets/ubermenu/config/config.lua", "ubermenu_config_backup.lua", true);
        }

        public void RestoreUbermenuConfig()
        {
            if (!File.Exists("ubermenu_config_backup.lua")) return;
            File.Copy("ubermenu_config_backup.lua", $"{ConfigBasePath}/presets/ubermenu/config/config.lua", true);
            File.Delete("ubermenu_config_backup.lua");
        }

        #endregion
    }
}
