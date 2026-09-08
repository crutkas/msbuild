// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if NETFRAMEWORK

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Execution;
using Microsoft.Build.Framework;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
using Microsoft.Build.UnitTests;
using Microsoft.Build.UnitTests.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.Engine.UnitTests;

public sealed class FrameworkTaskHostShutdown_Tests
{
    private readonly ITestOutputHelper _output;

    public FrameworkTaskHostShutdown_Tests(ITestOutputHelper output) => _output = output;

    private static string CoreDirectory => Path.Combine(RunnerUtilities.BootstrapRootPath, "core");

    private static string SdkDirectory => Path.Combine(CoreDirectory, "sdk", RunnerUtilities.BootstrapSdkVersion);

    [WindowsFullFrameworkOnlyTheory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void FrameworkShutdownRetainsTheLaunchIdentityAfterEndBuild(bool resetCaches, bool replaceBuildManager)
    {
        using TestEnvironment env = CreateEnvironment();
        using ProjectCollection collection = new();
        using BuildManager manager = new();
        string project = CreateProject(env);
        int processId = BuildAndGetProcessId(manager, collection, project);
        env.WithTransientProcess(processId);
        using Process process = Process.GetProcessById(processId);
        _ = process.Handle;
        BuildAndGetProcessId(manager, collection, project).ShouldBe(processId);
        process.HasExited.ShouldBeFalse();
        if (resetCaches)
        {
            manager.ResetCaches();
        }

        HandshakeOptions options = CommunicationsUtilities.GetHandshakeOptions(
            true, new TaskHostParameters(XMakeAttributes.MSBuildRuntimeValues.net, XMakeAttributes.GetCurrentMSBuildArchitecture()), nodeReuse: true);
        Handshake launchHandshake = NodeProviderOutOfProcTaskHost.GetHandshake(options, SdkDirectory);
        NodeProviderOutOfProcTaskHost.GetShutdownHandshakes(true)
            .Select(handshake => handshake.GetKey()).ShouldNotContain(launchHandshake.GetKey());
        NodeProviderOutOfProcTaskHost.GetRegisteredShutdownHandshake(process, true)
            .ShouldNotBeNull().GetKey().ShouldBe(launchHandshake.GetKey());
        NodeProviderOutOfProcTaskHost.GetRegisteredShutdownHandshake(process, false).ShouldBeNull();

        if (replaceBuildManager)
        {
            manager.Dispose();
            using BuildManager shutdownManager = new();
            shutdownManager.ShutdownAllNodes();
        }
        else
        {
            manager.ShutdownAllNodes();
        }

        process.WaitForExit(10_000).ShouldBeTrue($"SDK task host PID {processId} should exit after Framework API shutdown.");
        process.ExitCode.ShouldBe(0);
        NodeProviderOutOfProcTaskHost.GetRegisteredShutdownHandshake(process, true).ShouldBeNull();
    }

    [WindowsFullFrameworkOnlyFact]
    public void FrameworkShutdownDoesNotBroadenTheLaunchSaltOrSdkIdentity()
    {
        using TestEnvironment env = CreateEnvironment();
        string salt = Environment.GetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT")!;
        using ProjectCollection collection = new();
        using BuildManager manager = new();
        string project = CreateProject(env);
        int processId = BuildAndGetProcessId(manager, collection, project);
        env.WithTransientProcess(processId);
        using Process process = Process.GetProcessById(processId);
        _ = process.Handle;
        BuildAndGetProcessId(manager, collection, project).ShouldBe(processId);

        // This live host has the same user, salt, runtime and version, but another SDK's
        // tools directory. Acquiring one SDK host must not authorize that other identity.
        string otherToolsDirectory = CopyTaskHostFiles(env, includeAppHost: true);
        using Process unrelated = StartUnregisteredHost(env, otherToolsDirectory);
        NodeProviderOutOfProcTaskHost.GetRegisteredShutdownHandshake(unrelated, true).ShouldBeNull();

        env.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", Guid.NewGuid().ToString("N"));
        NodeProviderOutOfProcTaskHost.GetRegisteredShutdownHandshake(process, true).ShouldBeNull();
        manager.ShutdownAllNodes();
        process.HasExited.ShouldBeFalse();
        unrelated.HasExited.ShouldBeFalse();

        env.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", salt);
        manager.ResetCaches();
        manager.ShutdownAllNodes();
        process.WaitForExit(10_000).ShouldBeTrue();
        process.ExitCode.ShouldBe(0);
        unrelated.HasExited.ShouldBeFalse();
    }

    [WindowsFullFrameworkOnlyFact]
    public void FrameworkShutdownUsesTheLaunchIdentityForTheDotnetFallback()
    {
        using TestEnvironment env = CreateEnvironment();
        using ProjectCollection collection = new();
        using BuildManager manager = new();
        string toolsDirectory = CopyTaskHostFiles(env, includeAppHost: false);
        string project = CreateProject(env, toolsDirectory);
        int processId = BuildAndGetProcessId(manager, collection, project);
        env.WithTransientProcess(processId);
        using Process process = Process.GetProcessById(processId);
        _ = process.Handle;
        process.ProcessName.ShouldBe("dotnet", StringCompareShould.IgnoreCase);
        BuildAndGetProcessId(manager, collection, project).ShouldBe(processId);

        manager.ResetCaches();
        manager.ShutdownAllNodes();

        process.WaitForExit(10_000).ShouldBeTrue();
        process.ExitCode.ShouldBe(0);
    }

    private TestEnvironment CreateEnvironment()
    {
        TestEnvironment env = TestEnvironment.Create(_output);
        env.SetEnvironmentVariable("MSBUILDUSESERVER", "0");
        env.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", Guid.NewGuid().ToString("N"));
        env.SetEnvironmentVariable("DOTNET_GENERATE_ASPNET_CERTIFICATE", "false");
        env.SetEnvironmentVariable("DOTNET_ROOT", CoreDirectory);
        env.SetEnvironmentVariable("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR", CoreDirectory);
        env.SetEnvironmentVariable("MSBUILD_EXE_PATH", null);
        env.SetEnvironmentVariable("MSBUILDDISABLENODEREUSE", null);
        env.SetEnvironmentVariable("MSBUILDNOINPROCNODE", null);
        return env;
    }

    private static string CreateProject(TestEnvironment env, string? sdkDirectory = null)
    {
        string assembly = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", RunnerUtilities.LatestDotNetCoreForMSBuild, "ExampleTask.dll"));
        return env.CreateFile("Shutdown.proj", $"""
            <Project>
              <PropertyGroup>
                <DOTNET_HOST_PATH>{Path.Combine(CoreDirectory, "dotnet.exe")}</DOTNET_HOST_PATH>
                <NetCoreSdkRoot>{sdkDirectory ?? SdkDirectory}</NetCoreSdkRoot>
              </PropertyGroup>
              <UsingTask TaskName="Microsoft.Build.UnitTests.BackEnd.BuildProjectFileAndReportPidTask"
                         AssemblyFile="{assembly}" Runtime="NET" Architecture="CurrentArchitecture" />
              <Target Name="Probe" Returns="@(HostPid)">
                <BuildProjectFileAndReportPidTask>
                  <Output TaskParameter="ProcessId" ItemName="HostPid" />
                </BuildProjectFileAndReportPidTask>
              </Target>
            </Project>
            """).Path;
    }

    private static string CopyTaskHostFiles(TestEnvironment env, bool includeAppHost)
    {
        string directory = Path.Combine(env.CreateFolder().Path, RunnerUtilities.BootstrapSdkVersion);
        Directory.CreateDirectory(directory);
        foreach (string assembly in Directory.EnumerateFiles(SdkDirectory, "*.dll"))
        {
            File.Copy(assembly, Path.Combine(directory, Path.GetFileName(assembly)));
        }

        string[] hostFiles = ["MSBuild.deps.json", "MSBuild.runtimeconfig.json"];
        foreach (string name in hostFiles)
        {
            File.Copy(Path.Combine(SdkDirectory, name), Path.Combine(directory, name));
        }

        if (includeAppHost)
        {
            File.Copy(Path.Combine(SdkDirectory, "MSBuild.exe"), Path.Combine(directory, "MSBuild.exe"));
        }

        return directory;
    }

    private int BuildAndGetProcessId(BuildManager manager, ProjectCollection collection, string project)
    {
        MockLogger logger = new(_output);
        BuildParameters parameters = new(collection)
        {
            EnableNodeReuse = true,
            MaxNodeCount = 1,
            Loggers = [logger]
        };
        BuildResult result = manager.Build(parameters, new BuildRequestData(project, new Dictionary<string, string?>(), null, ["Probe"], null));
        result.ShouldHaveSucceeded();
        return int.Parse(result.ResultsByTarget["Probe"].Items.Single().ItemSpec);
    }

    private Process StartUnregisteredHost(TestEnvironment env, string toolsDirectory)
    {
        ProcessStartInfo startInfo = new(Path.Combine(toolsDirectory, "MSBuild.exe"), "/nologo /nodemode:2 /nodereuse:true")
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        startInfo.EnvironmentVariables.Remove("MSBUILD_EXE_PATH");
        string[] architectures = ["X86", "X64", "ARM64"];
        foreach (string architecture in architectures)
        {
            startInfo.EnvironmentVariables.Remove("DOTNET_ROOT_" + architecture);
        }

        Process process = Process.Start(startInfo).ShouldNotBeNull();
        env.WithTransientProcess(process.Id);
        _ = process.Handle;
        string pipeName = NamedPipeUtil.GetPlatformSpecificPipeName(process.Id);
        using NamedPipeClientStream ready = new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        NodeProviderOutOfProcBase.TryConnectToPipeStream(
            ready, pipeName, NodeProviderOutOfProc.GetHandshake(true, false), 30_000, out HandshakeResult result).ShouldBeFalse();
        result.Status.ShouldBe(HandshakeStatus.VersionMismatch);
        process.HasExited.ShouldBeFalse();
        _output.WriteLine($"Unregistered SDK host PID {process.Id}: {toolsDirectory}");
        return process;
    }
}

#endif
