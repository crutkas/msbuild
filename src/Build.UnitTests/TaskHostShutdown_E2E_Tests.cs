// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

#if NET

using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Internal;
using Microsoft.Build.UnitTests;
using Microsoft.Build.UnitTests.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.Engine.UnitTests;

public sealed class TaskHostShutdown_E2E_Tests
{
    private readonly ITestOutputHelper _output;

    public TaskHostShutdown_E2E_Tests(ITestOutputHelper output) => _output = output;

    [Fact]
    public void BuildServerShutdownStopsReusableNetTaskHost()
    {
        VerifyShutdown(RunnerUtilities.BootstrapMSBuildExecutablePath);
    }

    [WindowsOnlyFact]
    public void BuildServerShutdownStopsReusableX86FrameworkTaskHost()
    {
        VerifyShutdown(Path.Combine(FrameworkToolsDirectory, "MSBuild.exe"), FrameworkToolsDirectory);
    }

    [WindowsOnlyFact]
    public void BuildServerShutdownStopsReusableX64FrameworkTaskHost()
    {
        VerifyShutdown(Path.Combine(FrameworkToolsDirectory, "amd64", "MSBuild.exe"), FrameworkToolsDirectory);
    }

    [Fact]
    public void BuildServerShutdownDoesNotStopTaskHostWithAnotherSalt()
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.SetEnvironmentVariable("MSBUILDUSESERVER", "0");
        string firstSalt = Guid.NewGuid().ToString("N");
        env.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", firstSalt);
        using Process first = StartTaskHost(env, RunnerUtilities.BootstrapMSBuildExecutablePath);
        env.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", Guid.NewGuid().ToString("N"));
        using Process second = StartTaskHost(env, RunnerUtilities.BootstrapMSBuildExecutablePath);

        Shutdown();
        second.WaitForExit(10_000).ShouldBeTrue();
        second.ExitCode.ShouldBe(0);
        first.HasExited.ShouldBeFalse();

        env.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", firstSalt);
        Shutdown();
        first.WaitForExit(10_000).ShouldBeTrue();
        first.ExitCode.ShouldBe(0);
    }

    private static string FrameworkToolsDirectory
        => Path.Combine(RunnerUtilities.BootstrapRootPath, "net472", "MSBuild", "Current", "Bin");

    private void VerifyShutdown(string executable, string? toolsDirectory = null)
    {
        using TestEnvironment env = TestEnvironment.Create(_output);
        env.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", Guid.NewGuid().ToString("N"));
        env.SetEnvironmentVariable("MSBUILDUSESERVER", "0");
        using Process process = StartTaskHost(env, executable);

        Shutdown(toolsDirectory);

        process.WaitForExit(10_000).ShouldBeTrue($"Reusable task host PID {process.Id} should honor explicit non-reuse shutdown.");
        process.ExitCode.ShouldBe(0);
    }

    private Process StartTaskHost(TestEnvironment env, string executable)
    {
        string arguments = "/nologo /nodemode:2 /nodereuse:true";
        if (!OperatingSystem.IsWindows())
        {
            arguments = $"\"{Path.ChangeExtension(executable, ".dll")}\" {arguments}";
            executable = RunnerUtilities.BootstrapDotnetHostPath;
        }

        ProcessStartInfo startInfo = new(executable, arguments)
        {
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var variable in RunnerUtilities.GetBootstrapMSBuildEnvironmentVariables())
        {
            if (variable.Value is null)
            {
                startInfo.Environment.Remove(variable.Key);
            }
            else
            {
                startInfo.Environment[variable.Key] = variable.Value;
            }
        }

        Process process = Process.Start(startInfo).ShouldNotBeNull();
        env.WithTransientProcess(process.Id);
        _output.WriteLine($"Started task-owned host PID {process.Id}: {executable}");

        // Complete a rejected worker handshake to wait for this exact task host. Closing
        // an empty connection before the server accepts it can instead break its pipe.
        string pipeName = NamedPipeUtil.GetPlatformSpecificPipeName(process.Id);
        using NamedPipeClientStream ready = new(
            ".", pipeName, PipeDirection.InOut,
            PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        NodeProviderOutOfProcBase.TryConnectToPipeStream(
            ready, pipeName, NodeProviderOutOfProc.GetHandshake(true, false), 30_000, out HandshakeResult result).ShouldBeFalse();
        result.Status.ShouldBe(HandshakeStatus.VersionMismatch);
        process.HasExited.ShouldBeFalse();
        return process;
    }

    private void Shutdown(string? toolsDirectory = null)
    {
        var environment = RunnerUtilities.GetBootstrapMSBuildEnvironmentVariables();
        if (toolsDirectory is not null)
        {
            environment["MSBUILD_EXE_PATH"] = Path.Combine(toolsDirectory, "MSBuild.exe");
        }

        string output = RunnerUtilities.RunProcessAndGetOutput(
            RunnerUtilities.BootstrapDotnetHostPath, "build-server shutdown --msbuild",
            out bool success, outputHelper: _output, environmentVariables: environment);
        success.ShouldBeTrue(output);
    }
}

#endif
