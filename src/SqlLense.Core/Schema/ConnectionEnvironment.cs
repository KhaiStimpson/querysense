using System;

namespace SqlLense.Schema
{
    /// <summary>The connection string the CLI takes from the environment when --connection is not given.</summary>
    public static class ConnectionEnvironment
    {
        public const string Variable = "QUERYSENSE_CONNECTION";

        /// <summary>Deprecated alias of <see cref="Variable"/>, read when that is unset.</summary>
        public const string LegacyVariable = "SQLLENSE_CONNECTION";

        public static string? GetConnectionString()
        {
            foreach (string variable in new[] { Variable, LegacyVariable })
            {
                string value = Environment.GetEnvironmentVariable(variable);
                if (!string.IsNullOrWhiteSpace(value))
                {
                    return value;
                }
            }

            return null;
        }
    }
}
