using Nexus.Orchestrator.Core.Processes;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class CommandResolverTests
{
    private const string ComSpec = @"C:\Windows\System32\cmd.exe";

    [Fact]
    public void Resolves_cmd_shim_through_cmd_exe()
    {
        using var temp = new TempDirectory();
        var script = temp.CreateFile("npm.cmd");

        var resolution = CommandResolver.Resolve(
            "npm",
            new[] { "run", "dev" },
            searchPath: temp.Path,
            pathExtensions: ".CMD;.EXE",
            comspec: ComSpec);

        Assert.True(resolution.Succeeded, resolution.Error);
        Assert.Equal(ComSpec, resolution.FileName);
        Assert.Equal(script, resolution.ResolvedPath, ignoreCase: true);
        Assert.Equal($"/d /s /c \"\"{script}\" run dev\"", resolution.Arguments, ignoreCase: true);
    }

    [Fact]
    public void Resolves_exe_directly_with_escaped_arguments()
    {
        using var temp = new TempDirectory();
        var exe = temp.CreateFile("mvn.exe");

        var resolution = CommandResolver.Resolve(
            "mvn",
            new[] { "-Dfoo=hello world", "spring-boot:run" },
            searchPath: temp.Path,
            pathExtensions: ".EXE;.CMD");

        Assert.True(resolution.Succeeded, resolution.Error);
        Assert.Equal(exe, resolution.FileName, ignoreCase: true);
        Assert.Equal("\"-Dfoo=hello world\" spring-boot:run", resolution.Arguments);
    }

    [Fact]
    public void Resolves_ps1_through_powershell()
    {
        using var temp = new TempDirectory();
        var script = temp.CreateFile("build.ps1");

        var resolution = CommandResolver.Resolve(
            "build",
            new[] { "-Configuration", "Release" },
            searchPath: temp.Path,
            pathExtensions: ".PS1");

        Assert.True(resolution.Succeeded, resolution.Error);
        Assert.Equal("powershell.exe", resolution.FileName);
        var expectedPath = WindowsArgumentEscaper.Escape(script);
        Assert.Equal(
            $"-NoProfile -ExecutionPolicy Bypass -File {expectedPath} -Configuration Release",
            resolution.Arguments,
            ignoreCase: true);
    }

    [Fact]
    public void Resolves_absolute_path_with_spaces()
    {
        using var temp = new TempDirectory();
        var script = temp.CreateFile("tools with space/npm.cmd");

        var resolution = CommandResolver.Resolve(
            script,
            Array.Empty<string>(),
            comspec: ComSpec);

        Assert.True(resolution.Succeeded, resolution.Error);
        Assert.Equal(ComSpec, resolution.FileName);
        var resolvedPath = Path.GetFullPath(script);
        Assert.Equal($"/d /s /c \"\"{resolvedPath}\"\"", resolution.Arguments, ignoreCase: true);
    }

    [Fact]
    public void Returns_error_when_command_is_missing()
    {
        using var temp = new TempDirectory();

        var resolution = CommandResolver.Resolve(
            "does-not-exist-12345",
            searchPath: temp.Path,
            pathExtensions: ".EXE;.CMD");

        Assert.False(resolution.Succeeded);
        Assert.Contains("not found", resolution.Error, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Prefers_exe_over_cmd_in_same_directory()
    {
        using var temp = new TempDirectory();
        var exe = temp.CreateFile("tool.exe");
        temp.CreateFile("tool.cmd");

        var resolution = CommandResolver.Resolve(
            "tool",
            searchPath: temp.Path,
            pathExtensions: ".EXE;.CMD");

        Assert.True(resolution.Succeeded, resolution.Error);
        Assert.Equal(exe, resolution.FileName, ignoreCase: true);
    }

    [Fact]
    public void Ignores_unix_shim_when_a_windows_executable_exists()
    {
        using var temp = new TempDirectory();
        // Docker/Maven/Node ship an extensionless shell script next to the real binary.
        temp.CreateFile("docker", "#!/bin/sh\nexec docker.exe \"$@\"\n");
        var exe = temp.CreateFile("docker.exe");

        var resolution = CommandResolver.Resolve(
            "docker",
            searchPath: temp.Path,
            pathExtensions: ".COM;.EXE;.BAT;.CMD");

        Assert.True(resolution.Succeeded, resolution.Error);
        Assert.Equal(exe, resolution.FileName, ignoreCase: true);
    }

    [Fact]
    public void Accepts_extensionless_file_only_when_it_is_a_native_image()
    {
        using var temp = new TempDirectory();
        var native = temp.CreateFile("native", "MZ\u0000\u0000native payload");

        var resolution = CommandResolver.Resolve(
            "native",
            searchPath: temp.Path,
            pathExtensions: ".EXE;.CMD");

        Assert.True(resolution.Succeeded, resolution.Error);
        Assert.Equal(native, resolution.FileName, ignoreCase: true);
    }

    [Fact]
    public void Rejects_extensionless_shell_script_without_windows_counterpart()
    {
        using var temp = new TempDirectory();
        temp.CreateFile("onlysh", "#!/bin/sh\necho hi\n");

        var resolution = CommandResolver.Resolve(
            "onlysh",
            searchPath: temp.Path,
            pathExtensions: ".EXE;.CMD");

        Assert.False(resolution.Succeeded);
        Assert.Contains("not found", resolution.Error, StringComparison.OrdinalIgnoreCase);
    }
}
