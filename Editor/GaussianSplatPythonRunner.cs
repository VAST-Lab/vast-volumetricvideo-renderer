// SPDX-License-Identifier: MIT
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using GaussianSplatting.Runtime;
using UnityEditor;
using UnityEngine;
using Debug = UnityEngine.Debug;

namespace GaussianSplatting.Editor
{
    /// <summary>
    /// Cross-platform (Windows/macOS/Linux) bridge between Unity Editor and the package's Python tools
    /// (tools~/optimize_gallery_splat.py and tools~/extract_interior_colliders.py).
    /// </summary>
    public static class GaussianSplatPythonRunner
    {
        const string kCustomRunnerPrefKey = "GaussianSplatting.PythonOrUvExecutable";

        public static string CustomExecutablePath
        {
            get => EditorPrefs.GetString(kCustomRunnerPrefKey, "");
            set => EditorPrefs.SetString(kCustomRunnerPrefKey, value ?? "");
        }

        /// <summary>
        /// Resolves the physical folder of com.vastlab.vast-volumetricvideo-renderer on disk.
        /// </summary>
        public static string GetPackageRootPath()
        {
            var pkgInfo = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(GaussianSplatRenderer).Assembly);
            if (pkgInfo != null && !string.IsNullOrEmpty(pkgInfo.resolvedPath) && Directory.Exists(pkgInfo.resolvedPath))
                return pkgInfo.resolvedPath;

            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string fallback = Path.Combine(projectRoot, "_Packages", "vast-volumetricvideo-renderer");
            if (Directory.Exists(fallback))
                return fallback;

            return projectRoot;
        }

        public static string GetDefaultTestDataFolder()
        {
            string pkgRoot = GetPackageRootPath();
            string galleryDir = Path.Combine(pkgRoot, "test_data~", "gallery");
            if (Directory.Exists(galleryDir))
                return galleryDir;

            string testDataDir = Path.Combine(pkgRoot, "test_data~");
            if (Directory.Exists(testDataDir))
                return testDataDir;

            return Application.dataPath;
        }

        public static string GetToolScriptPath(string scriptFileName)
        {
            return Path.Combine(GetPackageRootPath(), "tools~", scriptFileName);
        }

        public static string ToProjectRelativeOrAbsolute(string fullPath)
        {
            if (string.IsNullOrWhiteSpace(fullPath)) return "";
            string normFull = Path.GetFullPath(fullPath).Replace('\\', '/');
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, "..")).Replace('\\', '/');
            if (!projectRoot.EndsWith("/")) projectRoot += "/";
            if (normFull.StartsWith(projectRoot, StringComparison.OrdinalIgnoreCase))
                return normFull.Substring(projectRoot.Length);
            return normFull;
        }

        public static string ResolveProjectOrAbsolutePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "";
            if (Path.IsPathRooted(path)) return Path.GetFullPath(path);
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            return Path.GetFullPath(Path.Combine(projectRoot, path));
        }

        /// <summary>
        /// Resolves the best available Python runner: prefers `uv` (which auto-manages PEP 723 dependencies),
        /// then falls back to `py -3`, `python`, or `python3`.
        /// </summary>
        public static bool TryResolvePythonRunner(out string executable, out string prefixArgs, out string description)
        {
            string custom = CustomExecutablePath.Trim();
            if (!string.IsNullOrEmpty(custom))
            {
                bool isUv = Path.GetFileNameWithoutExtension(custom).Equals("uv", StringComparison.OrdinalIgnoreCase);
                executable = custom;
                prefixArgs = isUv ? "run" : "";
                description = isUv ? $"uv ({custom})" : $"python ({custom})";
                return true;
            }

            bool isWindows = Application.platform == RuntimePlatform.WindowsEditor;

            // 1. Try uv (handles PEP 723 numpy/scipy/zstandard dependencies automatically)
            string uvPath = FindExecutable(isWindows ? "uv.exe" : "uv", isWindows);
            if (!string.IsNullOrEmpty(uvPath))
            {
                executable = uvPath;
                prefixArgs = "run";
                description = $"uv ({uvPath})";
                return true;
            }

            // 2. Fallback to system Python
            if (isWindows)
            {
                string pyLauncher = FindExecutable("py.exe", true);
                if (!string.IsNullOrEmpty(pyLauncher))
                {
                    executable = pyLauncher;
                    prefixArgs = "-3";
                    description = $"py -3 ({pyLauncher})";
                    return true;
                }
            }

            string[] pyNames = isWindows ? new[] { "python.exe", "python3.exe" } : new[] { "python3", "python" };
            foreach (string pyName in pyNames)
            {
                string found = FindExecutable(pyName, isWindows);
                if (!string.IsNullOrEmpty(found))
                {
                    executable = found;
                    prefixArgs = "";
                    description = $"{pyName} ({found})";
                    return true;
                }
            }

            executable = null;
            prefixArgs = "";
            description = "Not found (install uv or Python 3.10+)";
            return false;
        }

        static string FindExecutable(string fileName, bool isWindows)
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            char sep = isWindows ? ';' : ':';
            foreach (string dir in pathEnv.Split(sep, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string candidate = Path.Combine(dir.Trim(), fileName);
                    if (File.Exists(candidate))
                        return candidate;
                }
                catch { }
            }

            // Check common user-local install locations (e.g., Astral uv installer on Windows/macOS/Linux)
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrEmpty(home))
            {
                string[] extraDirs =
                {
                    Path.Combine(home, ".local", "bin"),
                    Path.Combine(home, ".cargo", "bin"),
                    Path.Combine(home, "AppData", "Local", "Programs", "Python", "Python314"),
                    Path.Combine(home, "AppData", "Local", "Programs", "Python", "Python313"),
                    Path.Combine(home, "AppData", "Local", "Programs", "Python", "Python312"),
                    Path.Combine(home, "AppData", "Local", "Programs", "Python", "Python311"),
                    "/usr/local/bin",
                    "/opt/homebrew/bin",
                };
                foreach (string dir in extraDirs)
                {
                    string candidate = Path.Combine(dir, fileName);
                    if (File.Exists(candidate))
                        return candidate;
                }
            }

            return null;
        }

        public static string GetExpectedOutputFilePath(GaussianSplatOptimizationSettings settings)
        {
            string baseName = settings.GetEffectiveBaseName();
            string folder = string.IsNullOrWhiteSpace(settings.outputFolder) ? "Assets/GaussianSplats" : settings.outputFolder.Trim().Replace('\\', '/').TrimEnd('/');

            if (settings.outputAssetMode == GaussianSplatOutputAssetMode.StreamingAssets)
            {
                if (!folder.StartsWith("Assets/StreamingAssets", StringComparison.OrdinalIgnoreCase))
                    folder = "Assets/StreamingAssets/GaussianSplats";
                return $"{folder}/{baseName}.spz";
            }

            if (!folder.StartsWith("Assets", StringComparison.OrdinalIgnoreCase))
                folder = "Assets/GaussianSplats";

            string ext = settings.outputAssetMode == GaussianSplatOutputAssetMode.TextAssetBytes ? ".spz.bytes" : ".spz";
            return $"{folder}/{baseName}{ext}";
        }

        public static string TryFindSiblingHybridMetadata(string plyPath)
        {
            if (string.IsNullOrWhiteSpace(plyPath))
                return "";

            string full = ResolveProjectOrAbsolutePath(plyPath);
            string dir = Path.GetDirectoryName(full);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return "";

            string stem = Path.GetFileNameWithoutExtension(full);
            string[] candidates =
            {
                Path.Combine(dir, "hybrid_metadata.json"),
                Path.Combine(dir, $"{stem}_hybrid_metadata.json"),
                Path.Combine(dir, $"{stem}.hybrid_metadata.json"),
            };

            for (int i = 0; i < candidates.Length; i++)
            {
                if (File.Exists(candidates[i]))
                    return ToProjectRelativeOrAbsolute(candidates[i]);
            }
            return "";
        }

        /// <summary>
        /// Runs optimize_gallery_splat.py, imports/refreshes the output asset, and wires GaussianSplatRenderer.
        /// </summary>
        public static bool RunOptimizationAndAssign(
            GaussianSplatOptimizationSettings settings,
            GaussianSplatRenderer renderer,
            GaussianSplatOptimizer optimizerComponent,
            out string outputFullPath,
            out string errorMessage)
        {
            return RunOptimizationAndAssign(
                settings,
                renderer,
                optimizerComponent,
                out outputFullPath,
                out _,
                out errorMessage);
        }

        public static bool RunOptimizationAndAssign(
            GaussianSplatOptimizationSettings settings,
            GaussianSplatRenderer renderer,
            GaussianSplatOptimizer optimizerComponent,
            out string outputFullPath,
            out Matrix4x4 unityFromSource,
            out string errorMessage)
        {
            outputFullPath = null;
            unityFromSource = Matrix4x4.identity;
            errorMessage = null;

            string inputFull = ResolveProjectOrAbsolutePath(settings.sourcePlyPath);
            if (string.IsNullOrEmpty(inputFull) || !File.Exists(inputFull))
            {
                errorMessage = $"Source PLY file not found: '{inputFull}'";
                return false;
            }

            string scriptPath = GetToolScriptPath("optimize_gallery_splat.py");
            if (!File.Exists(scriptPath))
            {
                errorMessage = $"Python optimizer script not found at '{scriptPath}'";
                return false;
            }

            string outRelAssetPath = GetExpectedOutputFilePath(settings);
            outputFullPath = ResolveProjectOrAbsolutePath(outRelAssetPath);
            string outDir = Path.GetDirectoryName(outputFullPath);
            if (!string.IsNullOrEmpty(outDir) && !Directory.Exists(outDir))
                Directory.CreateDirectory(outDir);

            string coordArg = settings.coordinateSystem switch
            {
                GaussianSplatCoordinateSystem.RightHandedZUp => "rh_zup",
                GaussianSplatCoordinateSystem.RightHandedYDown => "rh_ydown",
                GaussianSplatCoordinateSystem.RightHandedYUp => "rh_yup",
                _ => "raw"
            };
            string cleanupArg = settings.cleanupMode switch
            {
                GaussianSplatFloaterCleanupMode.Gentle => "gentle",
                GaussianSplatFloaterCleanupMode.Aggressive => "aggressive",
                _ => "off"
            };

            string transformJsonTemp = Path.Combine(Path.GetTempPath(), $"gs_transform_{Guid.NewGuid():N}.json");
            var inv = CultureInfo.InvariantCulture;
            var args = new StringBuilder();
            args.Append($"\"{inputFull}\" ");
            args.Append($"--out-file \"{outputFullPath}\" ");
            args.Append($"--coord {coordArg} ");
            args.Append($"--target-splats {Mathf.Max(0, settings.targetSplats)} ");
            args.Append($"--sh-degree {Mathf.Clamp(settings.shDegree, 0, 3)} ");
            args.Append($"--cleanup-mode {cleanupArg} ");
            args.Append($"--min-opacity {settings.minOpacity.ToString("G", inv)} ");
            args.Append($"--max-scale {settings.maxScale.ToString("G", inv)} ");
            args.Append($"--outlier-margin {settings.outlierMargin.ToString("G", inv)} ");
            args.Append($"--zstd-level {Mathf.Clamp(settings.zstdLevel, 1, 19)} ");
            args.Append($"--yaw-deg {settings.buildingYawDeg.ToString("G", inv)} ");
            args.Append($"--save-transform-json \"{transformJsonTemp}\" ");
            if (!settings.alignFloorToZero) args.Append("--no-floor-align ");
            if (!settings.levelFloorTilt) args.Append("--no-level-tilt ");
            if (!settings.alignWallsToAxes) args.Append("--no-wall-align ");

            bool hasParsedTransform = false;
            EditorUtility.DisplayProgressBar("Optimizing Gaussian Splat", $"Running optimize_gallery_splat.py on {Path.GetFileName(inputFull)}...", 0.35f);
            try
            {
                if (!RunPythonScript(scriptPath, args.ToString(), out string stdout, out string stderr))
                {
                    errorMessage = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                    return false;
                }
                Debug.Log($"[GaussianSplatOptimizer] Optimization finished:\n{stdout}");

                if (File.Exists(transformJsonTemp))
                {
                    string transformJson = File.ReadAllText(transformJsonTemp);
                    hasParsedTransform = GaussianSplatArtworkManifest.TryParseUnityFromSourceJson(transformJson, out unityFromSource);
                }
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                if (File.Exists(transformJsonTemp))
                {
                    try { File.Delete(transformJsonTemp); } catch { }
                }
            }

            // Refresh Unity AssetDatabase and assign to GaussianSplatRenderer
            AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);

            if (renderer != null)
            {
                renderer.m_CoordinateSystem = GaussianSplatCoordinateSystem.Raw; // Already baked into Unity LH Y-Up
                renderer.m_AlignFloorToZero = false;
                renderer.m_SHOrder = Mathf.Clamp(settings.shDegree, 0, 3);

                switch (settings.outputAssetMode)
                {
                    case GaussianSplatOutputAssetMode.SplatAsset:
                    {
                        AssetDatabase.ImportAsset(outRelAssetPath, ImportAssetOptions.ForceUpdate);
                        var asset = AssetDatabase.LoadAssetAtPath<GaussianSplatAsset>(outRelAssetPath);
                        if (asset == null)
                        {
                            errorMessage = $"Generated SPZ at '{outRelAssetPath}' but Unity did not import a GaussianSplatAsset. Check Console for importer errors.";
                            return false;
                        }
                        renderer.m_SourceType = GaussianSplatSourceType.SplatAsset;
                        renderer.m_SplatAsset = asset;
                        renderer.m_TextAsset = null;
                        renderer.m_SourcePath = "";
                        break;
                    }
                    case GaussianSplatOutputAssetMode.TextAssetBytes:
                    {
                        AssetDatabase.ImportAsset(outRelAssetPath, ImportAssetOptions.ForceUpdate);
                        var ta = AssetDatabase.LoadAssetAtPath<TextAsset>(outRelAssetPath);
                        if (ta == null)
                        {
                            errorMessage = $"Generated SPZ bytes at '{outRelAssetPath}' but failed to load TextAsset.";
                            return false;
                        }
                        renderer.m_SourceType = GaussianSplatSourceType.TextAssetBytes;
                        renderer.m_TextAsset = ta;
                        renderer.m_SplatAsset = null;
                        renderer.m_SourcePath = "";
                        break;
                    }
                    case GaussianSplatOutputAssetMode.StreamingAssets:
                    {
                        string prefix = "Assets/StreamingAssets/";
                        string streamingRel = outRelAssetPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                            ? outRelAssetPath.Substring(prefix.Length)
                            : outRelAssetPath;
                        renderer.m_SourceType = GaussianSplatSourceType.FileOrUrl;
                        renderer.m_SourcePath = streamingRel;
                        renderer.m_SplatAsset = null;
                        renderer.m_TextAsset = null;
                        break;
                    }
                }

                EditorUtility.SetDirty(renderer);
                renderer.Reload();

                if (hasParsedTransform && renderer.TryGetComponent<GaussianSplatArtworkBuilder>(out var artworkBuilder))
                {
                    artworkBuilder.SetUnityFromSource(unityFromSource);
                    EditorUtility.SetDirty(artworkBuilder);
                }
            }

            if (optimizerComponent != null)
            {
                optimizerComponent.m_Settings = settings.Clone();
                optimizerComponent.m_LastOutputPath = outRelAssetPath;
                optimizerComponent.m_LastOutputBytes = File.Exists(outputFullPath) ? new FileInfo(outputFullPath).Length : 0;
                optimizerComponent.m_LastGeneratedUtc = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss 'UTC'");
                if (hasParsedTransform)
                {
                    optimizerComponent.m_LastUnityFromSource = unityFromSource;
                    optimizerComponent.m_HasUnityFromSource = true;
                }
                EditorUtility.SetDirty(optimizerComponent);
            }

            return true;
        }

        /// <summary>
        /// Runs extract_interior_colliders.py on the optimized SPZ (or source PLY) and bakes child colliders
        /// directly into the scene without leaving a sidecar JSON file unless settings.saveSidecarJson is true.
        /// </summary>
        public static bool RunColliderExtractionAndBake(
            GaussianSplatOptimizationSettings settings,
            string inputSplatFullPath,
            GaussianSplatColliderBuilder colliderBuilder,
            out Vector3 suggestedSpawnLocal,
            out string errorMessage)
        {
            suggestedSpawnLocal = Vector3.zero;
            errorMessage = null;

            if (colliderBuilder == null)
            {
                errorMessage = "GaussianSplatColliderBuilder is null.";
                return false;
            }

            string scriptPath = GetToolScriptPath("extract_interior_colliders.py");
            if (!File.Exists(scriptPath))
            {
                errorMessage = $"Collider extractor script not found at '{scriptPath}'";
                return false;
            }

            if (string.IsNullOrEmpty(inputSplatFullPath) || !File.Exists(inputSplatFullPath))
            {
                errorMessage = $"Input splat file not found for collider extraction: '{inputSplatFullPath}'";
                return false;
            }

            string jsonOutPath;
            bool isTemp = !settings.saveSidecarJson;
            if (isTemp)
            {
                jsonOutPath = Path.Combine(Path.GetTempPath(), $"gs_colliders_{Guid.NewGuid():N}.json");
            }
            else
            {
                string dir = Path.GetDirectoryName(inputSplatFullPath);
                string stem = Path.GetFileNameWithoutExtension(inputSplatFullPath);
                if (stem.EndsWith(".spz", StringComparison.OrdinalIgnoreCase))
                    stem = Path.GetFileNameWithoutExtension(stem);
                jsonOutPath = Path.Combine(dir ?? Application.streamingAssetsPath, $"{stem}.colliders.json");
            }

            var inv = CultureInfo.InvariantCulture;
            var args = new StringBuilder();
            args.Append($"\"{inputSplatFullPath}\" ");
            args.Append($"--out-json \"{jsonOutPath}\" ");
            args.Append($"--cell-size {Mathf.Clamp(settings.gridCellSize, 0.04f, 0.25f).ToString("G", inv)} ");
            args.Append($"--wall-y-min {settings.wallSliceMinY.ToString("G", inv)} ");
            args.Append($"--wall-y-max {settings.wallSliceMaxY.ToString("G", inv)} ");
            args.Append($"--max-walls {Mathf.Clamp(settings.maxWalls, 4, 100)} ");

            EditorUtility.DisplayProgressBar("Extracting Interior Colliders", $"Analyzing {Path.GetFileName(inputSplatFullPath)}...", 0.75f);
            try
            {
                if (!RunPythonScript(scriptPath, args.ToString(), out string stdout, out string stderr))
                {
                    errorMessage = string.IsNullOrWhiteSpace(stderr) ? stdout : stderr;
                    return false;
                }
                Debug.Log($"[GaussianSplatColliderBuilder] Extraction finished:\n{stdout}");

                if (!File.Exists(jsonOutPath))
                {
                    errorMessage = $"Collider extractor did not produce output file: '{jsonOutPath}'";
                    return false;
                }

                string json = File.ReadAllText(jsonOutPath);
                colliderBuilder.m_IncludeCeiling = settings.includeCeiling;
                if (!colliderBuilder.BuildFromJson(json))
                {
                    errorMessage = colliderBuilder.lastError ?? "Failed to build colliders from extracted JSON.";
                    return false;
                }

                if (colliderBuilder.loadedManifest != null && colliderBuilder.loadedManifest.TryGetSuggestedSpawn(out Vector3 localSpawn))
                    suggestedSpawnLocal = localSpawn;

                if (settings.saveSidecarJson)
                {
                    AssetDatabase.Refresh();
                    string relJson = ToProjectRelativeOrAbsolute(jsonOutPath);
                    if (relJson.StartsWith("Assets/StreamingAssets/", StringComparison.OrdinalIgnoreCase))
                        colliderBuilder.m_ColliderJsonPath = relJson.Substring("Assets/StreamingAssets/".Length);
                    else
                        colliderBuilder.m_ColliderJsonPath = relJson;
                }
                else
                {
                    colliderBuilder.m_ColliderJsonPath = "";
                }

                EditorUtility.SetDirty(colliderBuilder.gameObject);
                SceneView.RepaintAll();
                return true;
            }
            finally
            {
                EditorUtility.ClearProgressBar();
                if (isTemp && File.Exists(jsonOutPath))
                {
                    try { File.Delete(jsonOutPath); } catch { }
                }
            }
        }

        static bool RunPythonScript(string scriptPath, string scriptArgs, out string stdout, out string stderr)
        {
            stdout = "";
            stderr = "";

            if (!TryResolvePythonRunner(out string exe, out string prefix, out _))
            {
                stderr = "Could not find `uv` or `python` on PATH. Install uv (https://docs.astral.sh/uv/) or Python 3.10+ with numpy/scipy, or set a custom executable path in the Splat Importer window.";
                return false;
            }

            string fullArgs = string.IsNullOrEmpty(prefix)
                ? $"\"{scriptPath}\" {scriptArgs}"
                : $"{prefix} \"{scriptPath}\" {scriptArgs}";

            var psi = new ProcessStartInfo
            {
                FileName = exe,
                Arguments = fullArgs,
                WorkingDirectory = Path.GetFullPath(Path.Combine(Application.dataPath, "..")),
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };

            try
            {
                using var proc = Process.Start(psi);
                if (proc == null)
                {
                    stderr = $"Failed to launch '{exe}'.";
                    return false;
                }

                var outTask = proc.StandardOutput.ReadToEndAsync();
                var errTask = proc.StandardError.ReadToEndAsync();
                proc.WaitForExit();
                stdout = outTask.Result;
                stderr = errTask.Result;
                return proc.ExitCode == 0;
            }
            catch (Exception e)
            {
                stderr = $"Exception launching '{exe} {fullArgs}': {e.Message}";
                return false;
            }
        }
    }
}
