using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using PoPunkouterSoftware.Infrastructure;
using Xunit;

namespace PoPunkouterSoftware.Unit;

/// <summary>DEPLOYED PACKAGES: the audit of the brain packages, model pins and stray model files in the UNITE apps.</summary>
public sealed class DeployedPackagesTests
{
    private const string Interface = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    [Fact]
    public void Scan_ChecksHashesStorePinsAndStrayFiles()
    {
        var root = Path.Combine(Path.GetTempPath(), "po-deployed-" + Guid.NewGuid().ToString("N"));
        try
        {
            var unite = Path.Combine(root, "PoPunkouterSoftware", "docs", "unite");
            Write(Path.Combine(unite, "creatures", "bot1", "contract.json"), $$$"""{"hashes":{"interface_sha256":"{{{Interface}}}"}}""");

            var repo = Path.Combine(root, "PoRobotTrain");
            // The older single-creature lock format: fields at the top level.
            Write(Path.Combine(repo, "contracts.lock.json"), $$$"""{"contract_version":3,"creature":"bot1","hashes":{"interface_sha256":"{{{Interface}}}"}}""");

            var onnx = Encoding.UTF8.GetBytes("onnx-bytes");
            var sha = Convert.ToHexStringLower(SHA256.HashData(onnx));
            AddPackage(repo, "good", onnx, sha);
            AddPackage(repo, "tampered", onnx, new string('0', 64));
            Write(Path.Combine(repo, "RobotControl", "models", "old.onnx"), "x");
            Write(Path.Combine(repo, "logs", "ckpt.pt"), "x"); // training logs are not deployed models

            var result = DeployedPackageScanner.Scan(root, unite, [new BrainStoreIndex.Entry("good", "release", sha, "UNITE", "bot1")]);

            var app = result.Apps.Single(a => a.Repo == "PoRobotTrain");
            app.Models.Should().ContainSingle(m => m.Id == "bot1" && m.State == "current");

            var good = app.Packages.Single(p => p.Name == "good");
            good.HashMatches.Should().BeTrue();
            good.StoreStatus.Should().Be("release");
            good.TrainIterations.Should().Be(250);
            good.FinalMeanReturn.Should().Be(12.5);
            good.Problems.Should().BeEmpty();
            (good.Scope, good.Ready).Should().Be(("portable", true));

            var tampered = app.Packages.Single(p => p.Name == "tampered");
            tampered.HashMatches.Should().BeFalse();
            tampered.Problems.Should().Contain(p => p.Contains("does not match", StringComparison.Ordinal));

            app.StrayFiles.Select(f => f.Path).Should().Equal("RobotControl/models/old.onnx");
            result.Apps.Where(a => a.Repo != "PoRobotTrain").Should().OnlyContain(a => !a.RepoFound);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    private static void AddPackage(string repo, string name, byte[] onnx, string claimedSha)
    {
        var dir = Path.Combine(repo, "unite", "brains", name);
        Directory.CreateDirectory(dir);
        File.WriteAllBytes(Path.Combine(dir, "policy.onnx"), onnx);
        Write(Path.Combine(dir, "policy.json"),
            $$$"""{"creature":"bot1","tier":"release","policy_sha256":"{{{claimedSha}}}","interface_sha256":"{{{Interface}}}","portable":true,"scope":"portable","ready":true}""");
        Write(Path.Combine(dir, "train_log.csv"), "iter,env_steps,mean_return\n1,100,1.0\n250,25000,12.5\n");
    }

    private static void Write(string path, string text)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }
}
