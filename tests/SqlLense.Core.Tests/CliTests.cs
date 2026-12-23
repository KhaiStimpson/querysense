using System.Diagnostics;
using Xunit;

namespace SqlLense.Core.Tests;

/// <summary>Runs the real <c>querysense</c> tool: scripts depend on its arguments, output and exit codes.</summary>
public sealed class CliTests : IDisposable
{
    private readonly string _temp = Directory.CreateTempSubdirectory("qs-cli-").FullName;

    public void Dispose() => Directory.Delete(_temp, recursive: true);

    [Theory]
    [InlineData(0, "--help")]
    [InlineData(0, "-h")]
    [InlineData(0, "help")]
    [InlineData(0, "refresh", "--help")]
    [InlineData(0, "where", "--solution", ".", "-h")]
    [InlineData(1)]
    public void Usage_goes_to_stdout(int exitCode, params string[] args)
    {
        (int ExitCode, string Output, string Error) result = Run(args);
        Assert.Equal((exitCode, ""), (result.ExitCode, result.Error));
        Assert.Contains("querysense refresh --connection <connection string>", result.Output);
        Assert.Contains("querysense where [--solution <dir>] [--database <name>]", result.Output);
    }

    [Fact]
    public void Where_prints_only_the_snapshot_path()
    {
        (int ExitCode, string Output, string Error) result = Run("where", "--solution", _temp, "--database", "Reporting");
        Assert.Equal((0, ""), (result.ExitCode, result.Error));
        string path = result.Output.TrimEnd();
        Assert.StartsWith(Path.Combine(_temp, "schemas"), path);
        Assert.Equal("Reporting.json", Path.GetFileName(path));
    }

    [Fact]
    public void Where_finds_the_solution_above_the_current_folder()
    {
        File.WriteAllText(Path.Combine(_temp, "App.sln"), "");
        Assert.Equal(Run("where", "--solution", _temp), Run("where"));
    }

    [Fact]
    public void Solution_may_be_the_solution_file()
    {
        string file = Path.Combine(_temp, "App.sln");
        File.WriteAllText(file, "");
        Assert.Equal(Run("where", "--solution", _temp), Run("where", "--solution", file));
    }

    [Theory]
    [InlineData("No solution found; pass --solution.", "where")]
    [InlineData("Missing --connection (or QUERYSENSE_CONNECTION).", "refresh")]
    [InlineData("No solution found; pass --solution or --out.", "refresh", "--connection", "Server=x")]
    [InlineData("Unknown command 'fetch'.", "fetch")]
    [InlineData("Unexpected argument 'x'.", "where", "x")]
    [InlineData("Unexpected argument '--solution'.", "where", "--solution")]
    [InlineData("Unknown option '--databse'.", "where", "--databse", "Reporting")]
    public void Bad_usage_is_exit_code_1(string error, params string[] args)
    {
        (int ExitCode, string Output, string Error) result = Run(args);
        Assert.Equal((1, error), (result.ExitCode, result.Error.TrimEnd()));
    }

    [Fact]
    public void Failed_refresh_is_exit_code_2_and_writes_nothing()
    {
        string file = Path.Combine(_temp, "out.json");
        (int ExitCode, string Output, string Error) result = Run("refresh", "--connection", "NotAKeyword=1", "--out", file);
        Assert.Equal(2, result.ExitCode);
        Assert.StartsWith("Schema refresh failed: ", result.Error);
        Assert.False(File.Exists(file));
    }

    private (int ExitCode, string Output, string Error) Run(params string[] args)
    {
        ProcessStartInfo start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _temp,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "querysense.dll"));
        foreach (string arg in args)
        {
            start.ArgumentList.Add(arg);
        }

        foreach (string name in new[] { "QUERYSENSE_CONNECTION", "SQLLENSE_CONNECTION", "SQLLENSE_SCHEMA_DIR" })
        {
            start.Environment.Remove(name);
        }

        start.Environment["QUERYSENSE_SCHEMA_DIR"] = Path.Combine(_temp, "schemas");

        using Process process = Process.Start(start)!;
        Task<string> error = process.StandardError.ReadToEndAsync();
        string output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, output, error.Result);
    }
}
