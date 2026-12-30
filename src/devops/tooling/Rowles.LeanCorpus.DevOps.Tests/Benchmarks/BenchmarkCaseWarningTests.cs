using Rowles.LeanCorpus.DevOps.Benchmarks;

namespace Rowles.LeanCorpus.DevOps.Tests.Benchmarks;

public sealed class BenchmarkCaseWarningTests
{
    [Fact]
    public void CoverageReadsPerCaseWarningCodesFromTheCanonicalReport()
    {
        string path = Path.Combine(RepositoryTemporaryStorage.GetAreaRoot("devops-tests"), "benchmark-warnings-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            File.WriteAllText(path, """
                {
                  "schemaVersion": 6,
                  "suites": [ { "benchmarks": [
                    { "displayInfo": "A.'one': DefaultJob", "warnings": [ { "code": "MinIterationTime" }, { "code": "BimodalDistribution" } ] },
                    { "displayInfo": "A.'two': DefaultJob", "warnings": [] },
                    { "displayInfo": "A.'three': DefaultJob", "warnings": [ { "code": "NoCanonicalStatistics" } ] },
                    { "displayInfo": "A.'three': DefaultJob", "warnings": [ { "code": "BimodalDistribution" } ] }
                  ] } ]
                }
                """);

            var warnings = BenchmarkCaseCoverage.ReadCaseWarnings(path);

            Assert.Equal(["BimodalDistribution", "MinIterationTime"], warnings["A.'one': DefaultJob"]);
            Assert.False(warnings.ContainsKey("A.'two': DefaultJob"));
            // Two rows of the same name keep the warnings of both.
            Assert.Equal(["BimodalDistribution", "NoCanonicalStatistics"], warnings["A.'three': DefaultJob"]);

            File.WriteAllText(path, """{"suites":[{"benchmarks":[{"displayInfo":"A","warnings":[{"code":42}]}]}]}""");
            Assert.Empty(BenchmarkCaseCoverage.ReadCaseWarnings(path));
            File.WriteAllText(path, """
                {"suites":[null,{"benchmarks":[null,{"displayInfo":"A","warnings":[null,{"code":42},{"code":"Valid"}]}]}]}
                """);
            Assert.Equal(["Valid"], BenchmarkCaseCoverage.ReadCaseWarnings(path)["A"]);
            Assert.Empty(BenchmarkCaseCoverage.ReadCaseWarnings(path + ".missing"));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
