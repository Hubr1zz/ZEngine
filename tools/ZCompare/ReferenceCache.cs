using System.IO.Compression;
using System.Text;
using ZEngine.WebGPU;

namespace ZCompare;

/// <summary>The adapter ZTestbed renders on (same request as GpuDevice: high performance, no surface) and its driver.</summary>
internal sealed record GpuIdentity(string Name, string Backend, string Driver)
{
    /// <summary>Folder name of the reference cache for this adapter and driver.</summary>
    public string CacheKey
    {
        get
        {
            var builder = new StringBuilder();
            foreach (var c in $"{Name} {Backend} {(Driver.Length > 0 ? Driver : "unknown-driver")}")
                builder.Append(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' ? c : '_');
            return builder.ToString();
        }
    }

    public static unsafe GpuIdentity Query()
    {
        var descriptor = new WGPUInstanceDescriptor();
        var instance = WGPU.CreateInstance(&descriptor);
        if (instance == null)
            throw new CheckErrorException("no GPU adapter available: wgpuCreateInstance failed");
        try
        {
            var options = new WGPURequestAdapterOptions { powerPreference = WGPUPowerPreference.HighPerformance };
            var adapter = WgpuUtil.RequestAdapterSync(instance, &options, out var message);
            if (adapter == null)
                throw new CheckErrorException($"no GPU adapter available: {message}");
            WGPUAdapterInfo info;
            if (WGPU.AdapterGetInfo(adapter, &info) != WGPUStatus.Success)
            {
                WGPU.AdapterRelease(adapter);
                throw new CheckErrorException("wgpuAdapterGetInfo failed");
            }
            var identity = new GpuIdentity(WgpuUtil.ToManaged(info.device), info.backendType.ToString(), WgpuUtil.ToManaged(info.description));
            WGPU.AdapterInfoFreeMembers(info);
            WGPU.AdapterRelease(adapter);
            return identity;
        }
        finally
        {
            WGPU.InstanceRelease(instance);
        }
    }
}

/// <summary>
/// Reference pictures rendered by the code of a trunk commit, cached outside the work tree under
/// <c>&lt;cache&gt;/&lt;adapter, backend, driver&gt;/&lt;commit&gt;/&lt;scene&gt;.png</c>. Entries are only added (a
/// finished folder is moved into place in one step); a lost cache only costs the time to rebuild it.
/// </summary>
internal sealed class ReferenceCache(string cacheRoot, GpuIdentity gpu, Git git, string workTreeRoot, StringBuilder log)
{
    private static readonly TimeSpan _buildTimeout = TimeSpan.FromMinutes(15);

    public static readonly TimeSpan RenderTimeout = TimeSpan.FromMinutes(5);

    public string DirectoryFor(string commit) => Path.Combine(cacheRoot, gpu.CacheKey, commit);

    public static string PicturePath(string directory, string scene) => Path.Combine(directory, scene + ".png");

    /// <summary>Returns the folder with one picture per scene of the commit's manifest, rendering it first when missing.</summary>
    public string Ensure(string commit, SceneManifest manifest, out bool rendered)
    {
        rendered = false;
        var final = DirectoryFor(commit);
        if (!Directory.Exists(final))
        {
            Render(commit, manifest, final);
            rendered = true;
        }
        foreach (var scene in manifest.Scenes)
        {
            if (!File.Exists(PicturePath(final, scene.Name)))
                throw new CheckErrorException($"reference cache is damaged (no {scene.Name}.png); delete {final} and run again");
        }
        return final;
    }

    private void Render(string commit, SceneManifest manifest, string final)
    {
        var work = Path.Combine(cacheRoot, "_b", $"{commit[..8]}-{Guid.NewGuid().ToString("N")[..4]}");
        var source = Path.Combine(work, "s");
        var pictures = Path.Combine(work, "p");
        try
        {
            Directory.CreateDirectory(pictures);
            var zip = Path.Combine(work, "tree.zip");
            git.Archive(commit, zip);
            ZipFile.ExtractToDirectory(zip, source);
            File.Delete(zip);
            CopyNativeLibraries(source);

            var build = Runner.Run("dotnet", ["build", "testbed/ZTestbed/ZTestbed.csproj", "-c", "Debug", "-nologo", "--disable-build-servers"], source, _buildTimeout);
            log.Append($"## reference build of {commit}\n{build.Output}\n");
            if (build.TimedOut)
                throw new CheckErrorException($"building the reference commit {commit[..8]} timed out");
            if (build.ExitCode != 0)
                throw new CheckErrorException($"the reference commit {commit[..8]} does not build:\n{Tail(build.Output, 15)}");
            var exe = FindTestbed(source) ?? throw new CheckErrorException($"the reference build of {commit[..8]} produced no ZTestbed.exe");

            foreach (var scene in manifest.Scenes)
            {
                var outDirectory = Path.Combine(work, "o", scene.Name);
                var run = Runner.Run(exe, scene.TestbedArguments(outDirectory), source, RenderTimeout);
                log.Append($"## reference render of {scene.Name} at {commit}\n{run.Output}\n");
                var frame = Path.Combine(outDirectory, "frame.png");
                if (run.TimedOut || run.ExitCode != 0 || !File.Exists(frame))
                    throw new CheckErrorException($"rendering scene '{scene.Name}' with the reference commit {commit[..8]} failed{(run.TimedOut ? " (timed out)" : "")}:\n{Tail(run.Output, 15)}");
                File.Move(frame, PicturePath(pictures, scene.Name));
            }
            Directory.CreateDirectory(Path.GetDirectoryName(final)!);
            try
            {
                Directory.Move(pictures, final);
            }
            catch (IOException) when (Directory.Exists(final))
            {
                // another check published the same commit first; both are renders of the same code
            }
        }
        finally
        {
            TryDelete(work);
        }
    }

    /// <summary>wgpu_native.dll is not committed: the reference build uses the work tree's copy.</summary>
    private void CopyNativeLibraries(string source)
    {
        const string relative = "src/ZEngine.WebGPU/native";
        var from = Path.Combine(workTreeRoot, relative);
        if (!Directory.Exists(from))
            throw new CheckErrorException($"{relative} is missing; run tools/gen-webgpu.ps1 -SkipGenerate");
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(source, relative, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target, true);
        }
    }

    public static string? FindTestbed(string root)
    {
        var bin = Path.Combine(root, "testbed", "ZTestbed", "bin", "Debug");
        if (!Directory.Exists(bin))
            return null;
        return Directory.EnumerateFiles(bin, "ZTestbed.exe", SearchOption.AllDirectories).OrderBy(path => path.Length).ThenBy(path => path, StringComparer.Ordinal).FirstOrDefault();
    }

    public static string Tail(string text, int lines)
    {
        var all = text.TrimEnd().Split('\n');
        return string.Join('\n', all.Skip(Math.Max(0, all.Length - lines)));
    }

    private void TryDelete(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Append($"note: could not delete {directory}: {e.Message}\n");
        }
    }
}
