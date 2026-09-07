// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.IO;
using System.Runtime.Versioning;
using Microsoft.Build.Framework;
using Microsoft.Build.Shared;
using Microsoft.Build.Tasks;
using Microsoft.Build.Utilities;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests.ResolveAssemblyReference_Tests;

public sealed class SystemStatePathKeys_Tests
{
    private readonly ITestOutputHelper _output;

    public SystemStatePathKeys_Tests(ITestOutputHelper output) => _output = output;

    [WindowsOnlyFact]
    public void CachePathKeys_SeparatorKeysShareStateAndPreserveDelegatePaths()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string native = Path.Combine(env.CreateFolder().Path, "Example.dll");
        string alternate = native.Replace('\\', '/');
        int timestamps = 0;
        int identities = 0;
        SystemState state = new(normalizePathKeys: true);
        state.SetGetLastWriteTime(path =>
        {
            path.ShouldBe(alternate);
            timestamps++;
            return DateTime.UtcNow;
        });
        GetAssemblyName getName = state.CacheDelegate((GetAssemblyName)(path =>
        {
            path.ShouldBe(alternate);
            identities++;
            return new AssemblyNameExtension("Example, Version=1.0.0.0");
        }));

        getName(alternate).FullName.ShouldBe(getName(native).FullName);
        state.GetFileState(alternate).ShouldBeSameAs(state.GetFileState(native));
        state.instanceLocalOutgoingFileStateCache.Count.ShouldBe(1);
        state.instanceLocalOutgoingFileStateCache.ShouldContainKey(native);
        timestamps.ShouldBe(1);
        identities.ShouldBe(1);
    }

    [WindowsOnlyFact]
    public void CachePathKeys_DefaultRetainsLegacySeparatorBehavior()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string native = Path.Combine(env.CreateFolder().Path, "Example.dll");
        SystemState state = new();
        state.SetGetLastWriteTime(_ => DateTime.UtcNow);

        state.GetFileState(native).ShouldNotBeSameAs(state.GetFileState(native.Replace('\\', '/')));
        state.instanceLocalOutgoingFileStateCache.Count.ShouldBe(2);
    }

    [WindowsOnlyFact]
    public void CachePathKeys_LegacySpellingLoadsWithoutAnIdentityRead()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        bool[] spellings = [false, true];
        foreach (bool alternateSpelling in spellings)
        {
            string folder = env.CreateFolder().Path;
            string native = Path.Combine(folder, "Example.dll");
            string key = alternateSpelling ? native.Replace('\\', '/') : native;
            string cachePath = Path.Combine(folder, "state.cache");
            DateTime modified = DateTime.UtcNow;
            var entry = new SystemState.FileState(modified)
            {
                Assembly = new AssemblyNameExtension("Example, Version=1.0.0.0"),
                dependencies = [new AssemblyNameExtension("Dependency, Version=2.0.0.0")],
                scatterFiles = ["module.netmodule"],
                frameworkName = new FrameworkName(".NETFramework,Version=v4.7.2"),
                RuntimeVersion = "v4.0.30319"
            };
            SystemState old = new();
            old.instanceLocalOutgoingFileStateCache[key] = entry;
            old.SerializeCache(cachePath, null);
            SystemState loaded = StateFileBase.DeserializeCache<SystemState>(
                cachePath, null, static t => new SystemState(t, normalizePathKeys: true));
            loaded.SetGetLastWriteTime(_ => modified);
            GetAssemblyName getName = loaded.CacheDelegate((GetAssemblyName)(_ => throw new InvalidOperationException("Unexpected identity read")));

            getName(native).FullName.ShouldBe(entry.Assembly.FullName);
            SystemState.FileState restored = loaded.GetFileState(key);
            restored.dependencies[0].FullName.ShouldBe(entry.dependencies[0].FullName);
            restored.scatterFiles.ShouldBe(entry.scatterFiles);
            restored.FrameworkNameAttribute.FullName.ShouldBe(entry.FrameworkNameAttribute.FullName);
            restored.RuntimeVersion.ShouldBe(entry.RuntimeVersion);
            loaded.instanceLocalOutgoingFileStateCache.Count.ShouldBe(1);
        }
    }

    [WindowsOnlyFact]
    public void CachePathKeys_CompetingLegacyAliasesFallBackInsteadOfChoosingAnIdentity()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string folder = env.CreateFolder().Path;
        string native = Path.Combine(folder, "Example.dll");
        string alternate = native.Replace('\\', '/');
        string cachePath = Path.Combine(folder, "state.cache");
        DateTime modified = DateTime.UtcNow;
        SystemState old = new();
        old.instanceLocalOutgoingFileStateCache[native] = new(modified) { Assembly = new AssemblyNameExtension("First") };
        old.instanceLocalOutgoingFileStateCache[alternate] = new(modified) { Assembly = new AssemblyNameExtension("Second") };
        old.SerializeCache(cachePath, null);
        SystemState loaded = StateFileBase.DeserializeCache<SystemState>(
            cachePath, null, static t => new SystemState(t, normalizePathKeys: true));
        loaded.instanceLocalFileStateCache.ShouldBeEmpty();
        loaded.SetGetLastWriteTime(_ => modified);
        int identities = 0;
        GetAssemblyName getName = loaded.CacheDelegate((GetAssemblyName)(_ =>
        {
            identities++;
            return new AssemblyNameExtension("Actual");
        }));

        getName(native).Name.ShouldBe("Actual");
        getName(alternate).Name.ShouldBe("Actual");
        identities.ShouldBe(1);
    }

    [Fact]
    public void CachePathKeys_CaseDistinctFilesStayDistinctAndDoNotConfuseLegacyReaders()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string folder = env.CreateFolder().Path;
        string upper = Path.Combine(folder, "Example.dll");
        string lower = Path.Combine(folder, "example.dll");
        if (NativeMethodsShared.IsWindows)
        {
            upper = upper.Replace('\\', '/');
        }
        SystemState state = new(normalizePathKeys: true);
        state.SetGetLastWriteTime(_ => DateTime.UtcNow);
        state.GetFileState(upper).Assembly = new AssemblyNameExtension("Upper");
        state.GetFileState(lower).Assembly = new AssemblyNameExtension("Lower");
        state.GetFileState(upper).Assembly.Name.ShouldBe("Upper");
        state.GetFileState(lower).Assembly.Name.ShouldBe("Lower");
        state.instanceLocalOutgoingFileStateCache.Count.ShouldBe(2);
        string cachePath = Path.Combine(folder, "state.cache");

        state.SerializeCache(cachePath, null);
        SystemState legacy = StateFileBase.DeserializeCache<SystemState>(cachePath, null);
        legacy.ShouldNotBeNull();
        legacy.instanceLocalFileStateCache.ShouldBeEmpty();
    }

    [UnixOnlyFact]
    public void CachePathKeys_LiteralBackslashDoesNotAliasADirectorySeparator()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string folder = env.CreateFolder().Path;
        string literal = Path.Combine(folder, @"sub\Example.dll");
        string nested = Path.Combine(folder, "sub", "Example.dll");
        Directory.CreateDirectory(Path.GetDirectoryName(nested)!);
        File.WriteAllText(literal, "literal");
        File.WriteAllText(nested, "nested");
        SystemState state = new(normalizePathKeys: true);
        state.SetGetLastWriteTime(File.GetLastWriteTimeUtc);

        state.CacheDelegate()(literal).ShouldBeTrue();
        state.CacheDelegate()(nested).ShouldBeTrue();
        state.GetFileState(literal).ShouldNotBeSameAs(state.GetFileState(nested));
        state.instanceLocalOutgoingFileStateCache.ShouldContainKey(literal);
        state.instanceLocalOutgoingFileStateCache.ShouldContainKey(nested);
    }

    [Fact]
    public void CachePathKeys_DeviceUncAndDriveRelativeSpellingsAreNotRewritten()
    {
        string[] paths = [@"\\?\C:/dir/a.dll", @"\\.\C:/dir/a.dll", @"\\server/share/a.dll", "C:dir/a.dll"];
        foreach (string path in paths)
        {
            SystemState.NormalizeCachePathKey(path).ShouldBe(path);
        }
    }

    [Fact]
    public void CachePathKeys_DotSegmentsAndReparseTraversalAreNotCollapsed()
    {
        const string path = "C:/link/../dir/./Example.dll";
        SystemState.NormalizeCachePathKey(path).ShouldBe(
            NativeMethodsShared.IsWindows ? @"C:\link\..\dir\.\Example.dll" : path);
    }

    [WindowsOnlyFact]
    public void CachePathKeys_InvalidDeviceSpellingStillReachesTheOriginalExistenceDelegate()
    {
        SystemState state = new(normalizePathKeys: true);
        const string valid = @"\\?\C:\Example.dll";
        const string invalid = @"\\?\C:/Example.dll";
        state.SetGetLastWriteTime(path => path == valid ? DateTime.UtcNow : DateTime.MinValue);
        FileExists exists = state.CacheDelegate();

        exists(valid).ShouldBeTrue();
        exists(invalid).ShouldBeFalse();
    }

    [Fact]
    public void CachePathKeys_ChangedTimestampInvalidatesProcessStateAcrossTasks()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string path = Path.Combine(env.CreateFolder().Path, "Example.dll");
        DateTime modified = DateTime.UtcNow;
        SystemState first = new(normalizePathKeys: true);
        first.SetGetLastWriteTime(_ => modified);
        first.GetFileState(path).Assembly = new AssemblyNameExtension("Before");
        SystemState second = new(normalizePathKeys: true);
        second.SetGetLastWriteTime(_ => modified.AddSeconds(1));
        GetAssemblyName getName = second.CacheDelegate((GetAssemblyName)(_ => new AssemblyNameExtension("After")));

        getName(path).Name.ShouldBe("After");
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("malformed")]
    [InlineData("version")]
    public void CachePathKeys_InvalidStateFallsBackWithoutAnError(string kind)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.SetEnvironmentVariable("MSBUILDRARCACHEPATHKEYS", "1");
        string cachePath = Path.Combine(env.CreateFolder().Path, "state.cache");
        var rar = new ResolveAssemblyReference { BuildEngine = new MockEngine(_output), StateFile = cachePath };
        if (kind == "malformed")
        {
            File.WriteAllBytes(cachePath, [StateFileBase.CurrentSerializationVersion, byte.MaxValue]);
        }
        else if (kind == "version")
        {
            File.WriteAllBytes(cachePath, [(byte)(StateFileBase.CurrentSerializationVersion - 1)]);
        }

        StateFileBase.DeserializeCache<SystemState>(
            cachePath, rar.Log, static t => new SystemState(t, normalizePathKeys: true)).ShouldBeNull();
        rar.ReadStateFile(File.Exists);
        rar._cache.ShouldNotBeNull();
        rar._cache.instanceLocalFileStateCache.ShouldBeEmpty();
        rar.Log.HasLoggedErrors.ShouldBeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CachePathKeys_SeedWritesOnlyUsedPrimaryAndDependencyStateAndRemainsIncremental(bool normalizePathKeys)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        string folder = env.CreateFolder().Path;
        string seedPath = Path.Combine(folder, "seed.cache");
        string projectCache = Path.Combine(folder, "project.cache");
        string primary = Path.Combine(folder, "Primary.dll");
        string dependency = Path.Combine(folder, "Dependency.dll");
        string unused = Path.Combine(folder, "Unused.dll");
        var rar = new ResolveAssemblyReference { BuildEngine = new MockEngine(_output) };
        SystemState seed = new();
        string[] paths = [primary, dependency, unused];
        foreach (string path in paths)
        {
            File.WriteAllText(path, "test state");
            seed.instanceLocalFileStateCache[path] = new(File.GetLastWriteTimeUtc(path))
            {
                Assembly = new AssemblyNameExtension(Path.GetFileNameWithoutExtension(path)),
                dependencies = path == primary ? [new AssemblyNameExtension("Dependency")] : [],
                scatterFiles = [],
                RuntimeVersion = "v4.0.30319"
            };
        }
        seed.SerializePrecomputedCache(new AbsolutePath(seedPath), rar.Log);
        SystemState loaded = SystemState.DeserializePrecomputedCaches(
            [new TaskItem(seedPath)], rar.Log, File.Exists,
            TaskEnvironment.CreateWithProjectDirectoryAndEnvironment(folder), normalizePathKeys);
        loaded.instanceLocalFileStateCache.Count.ShouldBe(3);
        loaded.SetGetLastWriteTime(File.GetLastWriteTimeUtc);
        loaded.GetFileState(primary).dependencies[0].Name.ShouldBe("Dependency");
        loaded.GetFileState(dependency).Assembly.Name.ShouldBe("Dependency");
        loaded.instanceLocalOutgoingFileStateCache.Count.ShouldBe(2);
        loaded.SerializeCache(projectCache, rar.Log);

        SystemState next = StateFileBase.DeserializeCache<SystemState>(
            projectCache, rar.Log, t => new SystemState(t, normalizePathKeys));
        next.instanceLocalFileStateCache.Count.ShouldBe(2);
        next.instanceLocalFileStateCache.ShouldNotContainKey(unused);
        next.SetGetLastWriteTime(File.GetLastWriteTimeUtc);
        next.GetFileState(primary);
        next.GetFileState(dependency);
        next.IsDirty.ShouldBeFalse();
        DateTime cacheTimestamp = File.GetLastWriteTimeUtc(projectCache);
        rar.StateFile = projectCache;
        rar._cache = next;
        rar.WriteStateFile();
        File.GetLastWriteTimeUtc(projectCache).ShouldBe(cacheTimestamp);
    }
}
