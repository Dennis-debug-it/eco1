using System.Text.RegularExpressions;

namespace Ecosys.Payroll.Tests;

/// <summary>
/// Tenant isolation may only be switched off for a scope that ends (TEN-01 in the November 2026 audit). Every call to
/// <c>SuppressTenantIsolation()</c> must be the subject of a <c>using</c>, so it is restored however the method exits.
/// </summary>
public class TenantIsolationSourceTests
{
    private static string SourceRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Ecosys.Payroll.slnx"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("Repository root not found."), "src");
    }

    [Fact]
    public void Every_suppression_is_a_using_scope()
    {
        var offenders = new List<string>();
        foreach (var file in Directory.EnumerateFiles(SourceRoot(), "*.cs", SearchOption.AllDirectories))
        {
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) continue;
            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i];
                if (!line.Contains("SuppressTenantIsolation()") || line.TrimStart().StartsWith("///") || line.Contains("public IDisposable SuppressTenantIsolation")) continue;
                if (!Regex.IsMatch(line, @"\busing\s*(var\s+\w+\s*=|\()")) offenders.Add($"{Path.GetFileName(file)}:{i + 1}: {line.Trim()}");
            }
        }
        Assert.Empty(offenders);
    }

    [Fact]
    public void Nothing_assigns_the_flag()
    {
        var offenders = Directory.EnumerateFiles(SourceRoot(), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"))
            .SelectMany(f => File.ReadAllLines(f).Select((l, i) => (f, l, i)))
            .Where(x => Regex.IsMatch(x.l, @"IgnoreTenantFilter\s*=[^=>]"))
            .Select(x => $"{Path.GetFileName(x.f)}:{x.i + 1}").ToList();
        Assert.Empty(offenders);
    }
}
