// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if NET
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Microsoft.Build.Framework;
using Microsoft.Build.UnitTests;
using Microsoft.Build.UnitTests.Shared;
using Microsoft.Build.Utilities;
using Shouldly;
using Xunit;

namespace Microsoft.Build.Tasks.UnitTests;

public sealed class FileApiPrototype_Tests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 1)]
    [InlineData(false, 4095)]
    [InlineData(true, 4095)]
    [InlineData(false, 4096)]
    [InlineData(true, 4096)]
    [InlineData(false, 8193)]
    [InlineData(true, 8193)]
    [InlineData(false, 131089)]
    [InlineData(true, 131089)]
    public void UnzipHandleMetadataPreservesPayloadAndTimestamp(bool enabled, int length)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.SetEnvironmentVariable(Unzip.HandleMetadataEnvVar, enabled ? "1" : null);
        env.SetEnvironmentVariable("MSBUILDFILEAPIDIAGNOSTICS", "1");
        var folder = env.CreateFolder();
        string archivePath = Path.Combine(folder.Path, "input.zip");
        string destination = Path.Combine(folder.Path, "output");
        byte[] payload = new byte[length];
        new Random(1729).NextBytes(payload);
        DateTime timestamp = new(2001, 2, 3, 4, 5, 6, DateTimeKind.Local);
        using (ZipArchive archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry("apphost", CompressionLevel.NoCompression);
            entry.LastWriteTime = timestamp;
            entry.ExternalAttributes = (int)(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute) << 16;
            using Stream stream = entry.Open();
            stream.Write(payload);
        }

        MockEngine engine = new();
        Unzip task = new()
        {
            BuildEngine = engine,
            TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            SourceFiles = [new TaskItem(archivePath)],
            DestinationFolder = new TaskItem(destination)
        };
        task.Execute().ShouldBeTrue(engine.Log);
        task.FileApiCounts.GetValueOrDefault(enabled ? "handle-timestamp" : "path-timestamp").ShouldBe(1);
        string extracted = Path.Combine(destination, "apphost");
        File.ReadAllBytes(extracted).ShouldBe(payload);
        File.GetLastWriteTimeUtc(extracted).ShouldBe(timestamp.ToUniversalTime());
        if (NativeMethodsShared.IsUnixLike)
        {
            (File.GetUnixFileMode(extracted) & UnixFileMode.UserExecute).ShouldBe(UnixFileMode.UserExecute);
        }

        // An unchanged extraction must not acquire another content handle, even when that would fail.
        using FileStream held = File.Open(extracted, FileMode.Open, FileAccess.Read, FileShare.None);
        task.Execute().ShouldBeTrue(engine.Log);
        task.FileApiCounts.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnzipHandleMetadataRespectsCancellation(bool enabled)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.SetEnvironmentVariable(Unzip.HandleMetadataEnvVar, enabled ? "1" : null);
        env.SetEnvironmentVariable("MSBUILDFILEAPIDIAGNOSTICS", "1");
        var folder = env.CreateFolder();
        Unzip task = new()
        {
            BuildEngine = new MockEngine(),
            TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
            SourceFiles = [new TaskItem(Path.Combine(folder.Path, "never-opened.zip"))],
            DestinationFolder = new TaskItem(Path.Combine(folder.Path, "output"))
        };
        task.Cancel();
        task.Execute().ShouldBeFalse();
        task.FileApiCounts.ShouldBeEmpty();
    }

#if FEATURE_WINDOWSINTEROP
    [WindowsOnlyTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void AtomicHardLinksPreserveNonTargetLinks(bool enabled, bool readOnlySource)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        SetCopyEnvironment(env, enabled);
        var folder = env.CreateFolder();
        string source = env.CreateFile(folder, "source", "new contents").Path;
        string witness = env.CreateFile(folder, "witness", "old contents").Path;
        string destination = Path.Combine(folder.Path, "destination");
        MockEngine engine = new();
        MakeLink(destination, witness, engine);
        if (readOnlySource)
        {
            File.SetAttributes(source, FileAttributes.ReadOnly);
        }

        Copy task = NewCopy(source, destination, engine);
        task.Execute().ShouldBeTrue(engine.Log);
        File.ReadAllText(witness).ShouldBe("old contents");
        File.ReadAllText(source).ShouldBe("new contents");
        File.ReadAllText(destination).ShouldBe("new contents");
        (File.GetAttributes(destination) & FileAttributes.ReadOnly).ShouldNotBe(FileAttributes.ReadOnly);
        File.WriteAllText(source, "updated through source");
        File.ReadAllText(destination).ShouldBe("updated through source");
        File.ReadAllText(witness).ShouldBe("old contents");
        (task.FileApiCounts.GetValueOrDefault("Succeeded") + task.FileApiCounts.GetValueOrDefault("legacy-hardlink")).ShouldBe(1);
        task.FileApiCounts.GetValueOrDefault("byte-copy").ShouldBe(0);
        if (!enabled)
        {
            task.FileApiCounts.GetValueOrDefault("attempted").ShouldBe(0);
        }
    }

    [WindowsOnlyTheory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, true, true)]
    public void AtomicHardLinksRespectReadOnly(bool enabled, bool overwrite, bool errorIfLinkFails)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        SetCopyEnvironment(env, enabled);
        var folder = env.CreateFolder();
        string source = env.CreateFile(folder, "source", "new contents").Path;
        string destination = env.CreateFile(folder, "destination", "old contents").Path;
        File.SetAttributes(destination, FileAttributes.ReadOnly);
        MockEngine engine = new();
        Copy task = NewCopy(source, destination, engine);
        task.OverwriteReadOnlyFiles = overwrite;
        task.ErrorIfLinkFails = errorIfLinkFails;
        task.Execute().ShouldBe(overwrite, engine.Log);
        File.ReadAllText(destination).ShouldBe(overwrite ? "new contents" : "old contents");
        File.ReadAllText(source).ShouldBe("new contents");
        if (!overwrite)
        {
            task.FileApiCounts.GetValueOrDefault("attempted").ShouldBe(0);
            (File.GetAttributes(destination) & FileAttributes.ReadOnly).ShouldBe(FileAttributes.ReadOnly);
        }
        File.SetAttributes(destination, FileAttributes.Normal);
    }

    [WindowsOnlyFact]
    public void AtomicHardLinkFailureNeverWritesThroughLockedDestination()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        SetCopyEnvironment(env, true);
        var folder = env.CreateFolder();
        string source = env.CreateFile(folder, "source", "new contents").Path;
        string witness = env.CreateFile(folder, "witness", "old contents").Path;
        string destination = Path.Combine(folder.Path, "destination");
        MockEngine engine = new();
        MakeLink(destination, witness, engine);
        Copy task = NewCopy(source, destination, engine);
        task.ErrorIfLinkFails = false;
        task.Retries = 1;
        task.RetryDelayMilliseconds = 1;
        using (FileStream held = File.Open(destination, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            task.Execute().ShouldBeFalse(engine.Log);
        }
        File.ReadAllText(witness).ShouldBe("old contents");
        File.ReadAllText(source).ShouldBe("new contents");
        task.FileApiCounts.GetValueOrDefault("Succeeded").ShouldBe(0);
        task.FileApiCounts.GetValueOrDefault("byte-copy").ShouldBe(0);
        task.WroteAtLeastOneFile.ShouldBeFalse();
        engine.AssertLogContains("MSB3026");
    }

    [WindowsOnlyTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AtomicHardLinksPreserveSameFileAndCancellation(bool distinctName)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        SetCopyEnvironment(env, true);
        var folder = env.CreateFolder();
        string source = env.CreateFile(folder, "source", "contents").Path;
        string destination = distinctName ? Path.Combine(folder.Path, "destination") : source;
        MockEngine engine = new();
        if (distinctName)
        {
            MakeLink(destination, source, engine);
        }
        Copy task = NewCopy(source, destination, engine);
        task.Execute().ShouldBeTrue(engine.Log);
        File.ReadAllText(destination).ShouldBe("contents");
        File.WriteAllText(source, "updated");
        File.ReadAllText(destination).ShouldBe("updated");
        if (!distinctName)
        {
            task.FileApiCounts.ShouldBeEmpty();
        }

        task = NewCopy(source, destination, engine);
        task.Cancel();
        task.Execute().ShouldBeFalse();
        File.ReadAllText(source).ShouldBe("updated");
    }

    [RequiresSymbolicLinksFact]
    public void AtomicHardLinksLeaveSymbolicLinkTargetUntouched()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        SetCopyEnvironment(env, true);
        var folder = env.CreateFolder();
        string source = env.CreateFile(folder, "source", "new contents").Path;
        string witness = env.CreateFile(folder, "witness", "old contents").Path;
        string destination = Path.Combine(folder.Path, "destination");
        File.CreateSymbolicLink(destination, witness);
        MockEngine engine = new();
        Copy task = NewCopy(source, destination, engine);
        task.Execute().ShouldBeTrue(engine.Log);
        File.ReadAllText(witness).ShouldBe("old contents");
        File.ReadAllText(destination).ShouldBe("new contents");
        (File.GetAttributes(destination) & FileAttributes.ReparsePoint).ShouldNotBe(FileAttributes.ReparsePoint);
        task.FileApiCounts.GetValueOrDefault("attempted").ShouldBe(0);
    }

    [WindowsOnlyTheory]
    [InlineData(false)]
    [InlineData(true)]
    public void AtomicHardLinksDoNotInheritUnsafeCopyWithoutDelete(bool readOnly)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        SetCopyEnvironment(env, true);
        env.SetEnvironmentVariable("MSBUILDCOPYWITHOUTDELETE", "1");
        var folder = env.CreateFolder();
        string source = env.CreateFile(folder, "source", "new contents").Path;
        string witness = env.CreateFile(folder, "witness", "old contents").Path;
        string destination = Path.Combine(folder.Path, "destination");
        MockEngine engine = new();
        MakeLink(destination, witness, engine);
        if (readOnly)
        {
            File.SetAttributes(destination, FileAttributes.ReadOnly);
        }
        Copy task = NewCopy(source, destination, engine);
        task.ErrorIfLinkFails = false;
        task.Execute().ShouldBe(!readOnly, engine.Log);
        File.ReadAllText(witness).ShouldBe("old contents");
        File.ReadAllText(destination).ShouldBe(readOnly ? "old contents" : "new contents");
        File.SetAttributes(witness, FileAttributes.Normal);
    }

    [WindowsOnlyFact]
    public void AtomicHardLinkDiagnosticsResetBeforeEarlyReturns()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        SetCopyEnvironment(env, true);
        var folder = env.CreateFolder();
        string source = env.CreateFile(folder, "source", "contents").Path;
        string destination = Path.Combine(folder.Path, "destination");
        Copy task = NewCopy(source, destination, new MockEngine());
        task.Execute().ShouldBeTrue();
        task.FileApiCounts.GetValueOrDefault("legacy-hardlink").ShouldBe(1);
        task.SourceFiles = [];
        task.Execute().ShouldBeTrue();
        task.FileApiCounts.ShouldBeEmpty();
        task.SourceFiles = [new TaskItem(source)];
        task.Execute().ShouldBeFalse();
        task.FileApiCounts.ShouldBeEmpty();
        env.SetEnvironmentVariable("MSBUILDFILEAPIDIAGNOSTICS", null);
        task.SourceFiles = [];
        task.Execute().ShouldBeTrue();
        task.FileApiCounts.ShouldBeNull();
    }

    private static void SetCopyEnvironment(TestEnvironment env, bool enabled)
    {
        env.SetEnvironmentVariable(Copy.AtomicHardlinksEnvVar, enabled ? "1" : null);
        env.SetEnvironmentVariable("MSBUILDFILEAPIDIAGNOSTICS", "1");
        env.SetEnvironmentVariable("MSBUILDCOPYWITHOUTDELETE", null);
    }

    private static Copy NewCopy(string source, string destination, MockEngine engine) => new()
    {
        BuildEngine = engine,
        TaskEnvironment = TaskEnvironmentHelper.CreateForTest(),
        SourceFiles = [new TaskItem(source)],
        DestinationFiles = [new TaskItem(destination)],
        UseHardlinksIfPossible = true,
        ErrorIfLinkFails = true,
        Retries = 0
    };

    private static void MakeLink(string destination, string source, MockEngine engine)
    {
        string error = "";
        NativeMethods.MakeHardLink(destination, source, ref error, new Copy { BuildEngine = engine }.Log).ShouldBeTrue(error);
    }
#endif
}
#endif
