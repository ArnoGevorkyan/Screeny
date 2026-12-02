using Microsoft.VisualStudio.TestTools.UnitTesting;
using ScreenTimeTracker.Helpers;
using ScreenTimeTracker.Models;

namespace ScreenTimeTracker.Core.Tests;

[TestClass]
public sealed class ExecutableMetadataTests
{
    private const string LocalPath = @"C:\Fixture\Example.exe";

    [TestMethod]
    [DataRow(DriveType.Network, "Saved product", "Saved product")]
    [DataRow(DriveType.Network, "", "Example")]
    [DataRow(DriveType.Unknown, "", "Example")]
    [DataRow(DriveType.NoRootDirectory, "Saved product", "Saved product")]
    public void ProcessApplicationRecord_UnconfirmedLocalDrive_SkipsVersionRead(
        DriveType driveType, string priorName, string expectedName)
    {
        var record = new AppUsageRecord { ProcessId = 42, ProcessName = "Example (x64)", ApplicationName = priorName };
        var reads = 0;
        ApplicationProcessingHelper.ProcessApplicationRecord(record, _ => LocalPath, _ =>
        {
            reads++;
            return ("Different product", null);
        }, _ => driveType);

        Assert.AreEqual(0, reads);
        Assert.AreEqual(expectedName, record.ApplicationName);
        Assert.AreEqual("Example", record.ProcessName);
        Assert.AreEqual(42, record.ProcessId);
    }

    [TestMethod]
    [DataRow(null)]
    [DataRow(@"Fixture\Example.exe")]
    public void ProcessApplicationRecord_NoDriveRoot_UsesProcessNameWithoutProbing(string? path)
    {
        var record = new AppUsageRecord { ProcessId = 42, ProcessName = "Example" };
        ApplicationProcessingHelper.ProcessApplicationRecord(record, _ => path,
            _ => throw new AssertFailedException("Unexpected version read."),
            _ => throw new AssertFailedException("Unexpected drive probe."));

        Assert.AreEqual("Example", record.ApplicationName);
    }

    [TestMethod]
    [DataRow("Example product", "Example description", "Example product")]
    [DataRow("Microsoft® Windows® Operating System", "Example description", "Example description")]
    [DataRow("", "", "Example")]
    public void ProcessApplicationRecord_LocalDrive_UsesMetadataOrExistingFallback(
        string product, string description, string expectedName)
    {
        var record = new AppUsageRecord { ProcessId = 42, ProcessName = "Example" };
        var reads = 0;
        var classified = false;
        ApplicationProcessingHelper.ProcessApplicationRecord(record, _ => LocalPath, path =>
        {
            Assert.IsTrue(classified);
            Assert.AreEqual(LocalPath, path);
            reads++;
            return (product, description);
        }, root =>
        {
            Assert.AreEqual(@"C:\", root);
            classified = true;
            return DriveType.Fixed;
        });

        Assert.AreEqual(1, reads);
        Assert.AreEqual(expectedName, record.ApplicationName);
        Assert.AreEqual("Example", record.ProcessName);
    }
}
