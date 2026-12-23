using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Data.SqlClient;
using SqlLense.Schema;
using SqlLense.SchemaReader;

namespace SqlLense.Cli;

internal static class Program
{
    private const string Usage = """
        querysense - database schema snapshots for Sagaro QuerySense

        Usage:
          querysense refresh --connection <connection string> [--solution <dir>] [--database <name>] [--out <file>]
          querysense where [--solution <dir>] [--database <name>]

        Options:
          --connection  SQL Server connection string (any Microsoft.Data.SqlClient auth mode, incl. Entra ID).
                        Defaults to the QUERYSENSE_CONNECTION environment variable.
          --solution    Solution folder or file. Defaults to the nearest folder above the current one with a .sln/.slnx.
          --database    Snapshot name for multi-database solutions (MSBuild: QuerySenseDatabase). Default: "default".
          --out         Write the snapshot to this file instead of the per-user location.
        """;

    private static readonly string[] s_options = { "connection", "solution", "database", "out" };

    public static async Task<int> Main(string[] args)
    {
        if (args.Length == 0 || args[0] == "help" || args.Any(a => a is "-h" or "--help"))
        {
            Console.WriteLine(Usage);
            return args.Length == 0 ? 1 : 0;
        }

        Dictionary<string, string> options;
        try
        {
            options = ParseOptions(args.Skip(1).ToArray());
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 1;
        }

        string? solution = options.GetValueOrDefault("solution");
        string? solutionDir = (File.Exists(solution) ? Path.GetDirectoryName(Path.GetFullPath(solution)) : solution) ?? SchemaLocator.FindSolutionDirectory(Environment.CurrentDirectory);
        string? database = options.GetValueOrDefault("database");
        string? path = SchemaLocator.GetSnapshotPath(options.GetValueOrDefault("out"), solutionDir, database);

        switch (args[0])
        {
            case "where":
                if (path == null)
                {
                    Console.Error.WriteLine("No solution found; pass --solution.");
                    return 1;
                }

                Console.WriteLine(path);
                return 0;

            case "refresh":
                string? connectionString = options.GetValueOrDefault("connection") ?? ConnectionEnvironment.GetConnectionString();
                if (string.IsNullOrWhiteSpace(connectionString))
                {
                    Console.Error.WriteLine("Missing --connection (or QUERYSENSE_CONNECTION).");
                    return 1;
                }

                if (path == null)
                {
                    Console.Error.WriteLine("No solution found; pass --solution or --out.");
                    return 1;
                }

                try
                {
                    await using SqlConnection connection = new SqlConnection(connectionString);
                    DatabaseSchema schema = await SqlServerSchemaReader.ReadAsync(connection);
                    SchemaSnapshotSerializer.Save(schema, path);
                    Console.WriteLine($"Wrote {schema.Objects.Count} objects from '{schema.DatabaseName}' to {path}");
                    return 0;
                }
                catch (Exception ex) when (ex is SqlException or InvalidOperationException or IOException or UnauthorizedAccessException or ArgumentException)
                {
                    Console.Error.WriteLine("Schema refresh failed: " + ex.Message);
                    return 2;
                }

            default:
                Console.Error.WriteLine($"Unknown command '{args[0]}'.");
                Console.WriteLine(Usage);
                return 1;
        }
    }

    private static Dictionary<string, string> ParseOptions(string[] args)
    {
        Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < args.Length; i++)
        {
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || i + 1 >= args.Length)
            {
                throw new ArgumentException($"Unexpected argument '{args[i]}'.");
            }

            string name = args[i].Substring(2);
            if (!s_options.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                throw new ArgumentException($"Unknown option '{args[i]}'.");
            }

            result[name] = args[++i];
        }

        return result;
    }
}
