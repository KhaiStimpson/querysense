namespace SqlLense.Vsix
{
    /// <summary>
    /// What Help &gt; About shows. <see cref="Version"/> must equal <c>Directory.Build.props</c>
    /// <c>&lt;Version&gt;</c> and the manifest's <c>Identity/@Version</c>; <c>tools/gauge-check.ps1</c> fails otherwise.
    /// </summary>
    internal static class ProductInfo
    {
        public const string Version = "0.2.0";
    }
}
