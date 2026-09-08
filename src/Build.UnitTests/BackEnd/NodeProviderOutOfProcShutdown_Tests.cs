// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Microsoft.Build.BackEnd;
using Microsoft.Build.Framework;
using Microsoft.Build.Internal;
using Microsoft.Build.Shared;
using Shouldly;
using Xunit;

namespace Microsoft.Build.UnitTests.BackEnd;

public sealed class NodeProviderOutOfProcShutdown_Tests
{
    private readonly ITestOutputHelper _output;

    public NodeProviderOutOfProcShutdown_Tests(ITestOutputHelper output) => _output = output;

    public static IEnumerable<object[]> TaskHostConfigurations()
    {
        string[] architectures =
        [
            XMakeAttributes.MSBuildArchitectureValues.x86,
            XMakeAttributes.MSBuildArchitectureValues.x64,
            XMakeAttributes.MSBuildArchitectureValues.arm64
        ];

        bool[] reuseSettings = [false, true];
        foreach (bool reuse in reuseSettings)
        {
            foreach (string architecture in architectures)
            {
                yield return [XMakeAttributes.MSBuildRuntimeValues.net, architecture, reuse];
                if (NativeMethodsShared.IsWindows)
                {
                    yield return [XMakeAttributes.MSBuildRuntimeValues.clr4, architecture, reuse];
                    if (architecture != XMakeAttributes.MSBuildArchitectureValues.arm64)
                    {
                        yield return [XMakeAttributes.MSBuildRuntimeValues.clr2, architecture, reuse];
                    }
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(TaskHostConfigurations))]
    public void DefaultShutdownCandidatesUseTheLocalToolsIdentity(string runtime, string architecture, bool reuse)
    {
        HandshakeOptions options = CommunicationsUtilities.GetHandshakeOptions(
            taskHost: true,
            taskHostParameters: new TaskHostParameters(runtime, architecture),
            nodeReuse: reuse);

        Handshake expected = runtime == XMakeAttributes.MSBuildRuntimeValues.clr2
            ? new Handshake(options, Path.GetDirectoryName(NodeProviderOutOfProcTaskHost.GetMSBuildExecutablePathForNonNETRuntimes(options))!)
            : new Handshake(options);

        NodeProviderOutOfProcTaskHost.GetShutdownHandshakes(reuse)
            .Select(handshake => handshake.GetKey()).ShouldContain(expected.GetKey());
        options.HasFlag(HandshakeOptions.NodeReuse).ShouldBe(reuse && runtime != XMakeAttributes.MSBuildRuntimeValues.clr2);
        options.HasFlag(HandshakeOptions.LowPriority).ShouldBeFalse();
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    public void ShutdownConnectsToWorkersAndTaskHosts(bool taskHost, bool reuse, bool lowPriority)
    {
        using TestEnvironment env = CreateEnvironment();
        using Process process = Process.GetCurrentProcess();
        Handshake expected = taskHost
            ? new(CommunicationsUtilities.GetHandshakeOptions(true, TaskHostParameters.Empty, nodeReuse: reuse))
            : NodeProviderOutOfProc.GetHandshake(reuse, lowPriority);
        using TestEndpoint endpoint = new(expected);

        using Stream stream = new TestProvider().TryConnectToProcessForShutdown(
            process.Id, GetHandshakes(reuse), out HandshakeResult result, out Handshake connectedHandshake);
        stream.ShouldNotBeNull();
        result.Status.ShouldBe(HandshakeStatus.Success);
        result.NegotiatedPacketVersion.ShouldBe(NodePacketTypeExtensions.PacketVersion);
        connectedHandshake.HandshakeOptions.HasFlag(HandshakeOptions.TaskHost).ShouldBe(taskHost);
        connectedHandshake.HandshakeOptions.HasFlag(HandshakeOptions.NodeReuse).ShouldBe(reuse);

        NodeProviderOutOfProcBase.NodeContext context = new(
            0, process, stream, new NodePacketFactory(), _ => { }, result.NegotiatedPacketVersion, connectedHandshake.HandshakeOptions);
        context.SendShutdownPacket();
        endpoint.ReceiveBuildComplete().PrepareForReuse.ShouldBeFalse();
    }

    [Theory]
    [InlineData("salt")]
    [InlineData("tools")]
    [InlineData("reuse")]
    [InlineData("elevation")]
    [InlineData("sidecar")]
    public void ShutdownRejectsAnotherIdentityAndLeavesTheEndpointListening(string mismatch)
    {
        using TestEnvironment env = CreateEnvironment();
        using Process process = Process.GetCurrentProcess();
        HandshakeOptions options = CommunicationsUtilities.GetHandshakeOptions(true, TaskHostParameters.Empty, nodeReuse: true);
        options = mismatch switch
        {
            "reuse" => options & ~HandshakeOptions.NodeReuse,
            "elevation" => options ^ HandshakeOptions.Administrator,
            "sidecar" => options | HandshakeOptions.SidecarTaskHost,
            "tools" => options | HandshakeOptions.NET,
            _ => options
        };
        Handshake expected = mismatch == "tools" ? new(options, env.CreateFolder().Path) : new(options);
        using TestEndpoint endpoint = new(expected);
        if (mismatch == "salt")
        {
            env.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", Guid.NewGuid().ToString("N"));
        }

        TestProvider provider = new();
        using Stream rejected = provider.TryConnectToProcessForShutdown(process.Id, GetHandshakes(reuse: true), out _, out _);
        rejected.ShouldBeNull();

        // A rejected shutdown must not tear down or consume a node belonging to another identity.
        using Stream accepted = provider.TryConnectToProcessForShutdown(process.Id, [expected], out _, out _);
        accepted.ShouldNotBeNull();
    }

    [Theory]
    [InlineData("runtime")]
    [InlineData("architecture")]
    [InlineData("version")]
    public void ShutdownConnectionStillValidatesHandshakeComponents(string mismatch)
    {
        using TestEnvironment env = CreateEnvironment();
        using Process process = Process.GetCurrentProcess();
        Handshake expected = NodeProviderOutOfProc.GetHandshake(true, false);
        HandshakeOptions options = expected.HandshakeOptions;
        Handshake wrong = mismatch switch
        {
            "runtime" => new Handshake(options | HandshakeOptions.NET),
            "architecture" => new Handshake(
                (options & ~(HandshakeOptions.X64 | HandshakeOptions.Arm64))
                | (options.HasFlag(HandshakeOptions.X64) ? HandshakeOptions.Arm64 : HandshakeOptions.X64)),
            _ => new DifferentVersionHandshake(options)
        };
        using TestEndpoint endpoint = new(expected);
        TestProvider provider = new();

        using Stream rejected = provider.TryConnectToProcessForShutdown(process.Id, [wrong], out _, out _);
        rejected.ShouldBeNull();
        using Stream accepted = provider.TryConnectToProcessForShutdown(process.Id, [expected], out _, out _);
        accepted.ShouldNotBeNull();
    }

    [Theory]
    [InlineData((int)HandshakeOptions.None)]
    [InlineData((int)HandshakeOptions.TaskHost)]
    [InlineData((int)(HandshakeOptions.TaskHost | HandshakeOptions.NET))]
    [InlineData((int)(HandshakeOptions.TaskHost | HandshakeOptions.CLR2))]
    public void ShutdownPacketIsWrittenBeforeTheConnectionIsDisposed(int options)
    {
        using Process process = Process.GetCurrentProcess();
        using MemoryStream stream = new();
        NodeProviderOutOfProcBase.NodeContext context = new(
            0, process, stream, new NodePacketFactory(), _ => { }, NodePacketTypeExtensions.PacketVersion, (HandshakeOptions)options);
        context.SendShutdownPacket();

        byte[] bytes = stream.ToArray();
        NodePacketTypeExtensions.GetNodePacketType(bytes[0]).ShouldBe(NodePacketType.NodeBuildComplete);
        BitConverter.ToInt32(bytes, 1).ShouldBe(bytes.Length - 5);
        stream.Position = 5;
        if (NodePacketTypeExtensions.HasExtendedHeader(bytes[0]))
        {
            NodePacketTypeExtensions.ReadVersion(stream).ShouldBe(NodePacketTypeExtensions.PacketVersion);
        }

        using ITranslator translator = BinaryTranslator.GetReadTranslator(stream, InterningBinaryReader.CreateSharedBuffer());
        NodeBuildComplete.FactoryForDeserialization(translator).PrepareForReuse.ShouldBeFalse();
        stream.Position.ShouldBe(stream.Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ShutdownDoesNotHidePacketWriteFailures(bool disposed)
    {
        using Process process = Process.GetCurrentProcess();
        Exception failure = disposed ? new ObjectDisposedException("pipe") : new IOException("pipe write failed");
        using FailingWriteStream stream = new(failure);
        NodeProviderOutOfProcBase.NodeContext context = new(
            0, process, stream, new NodePacketFactory(), _ => { }, NodePacketTypeExtensions.PacketVersion);

        Should.Throw<Exception>(context.SendShutdownPacket).ShouldBeSameAs(failure);
    }

    [Fact]
    public void ShutdownConnectionAttemptsAreBoundedWhenThereIsNoPipe()
    {
        using TestEnvironment env = CreateEnvironment();
        using Process process = Process.GetCurrentProcess();
        Stopwatch timer = Stopwatch.StartNew();

        using Stream stream = new TestProvider().TryConnectToProcessForShutdown(process.Id, GetHandshakes(true), out _, out _);

        stream.ShouldBeNull();
        timer.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(5));
    }

    private TestEnvironment CreateEnvironment()
    {
        TestEnvironment env = TestEnvironment.Create(_output);
        env.SetEnvironmentVariable("MSBUILDNODEHANDSHAKESALT", Guid.NewGuid().ToString("N"));
        env.SetEnvironmentVariable("MSBUILDNODECONNECTIONTIMEOUT", "5000");
        return env;
    }

    private static Handshake[] GetHandshakes(bool reuse) =>
    [
        NodeProviderOutOfProc.GetHandshake(reuse, false),
        NodeProviderOutOfProc.GetHandshake(reuse, true),
        .. NodeProviderOutOfProcTaskHost.GetShutdownHandshakes(reuse)
    ];

    private sealed class TestProvider : NodeProviderOutOfProcBase;

    private sealed class TestEndpoint : NodeEndpointOutOfProcBase, INodePacketHandler, IDisposable
    {
        private readonly Handshake _handshake;
        private readonly ManualResetEventSlim _received = new();
        private NodeBuildComplete? _packet;

        internal TestEndpoint(Handshake handshake)
        {
            _handshake = handshake;
            InternalConstruct(parentPacketVersion: NodePacketTypeExtensions.PacketVersion);
            NodePacketFactory factory = new();
            factory.RegisterPacketHandler(NodePacketType.NodeBuildComplete, NodeBuildComplete.FactoryForDeserialization, this);
            Listen(factory);
        }

        protected override Handshake GetHandshake() => _handshake;

        public void PacketReceived(int nodeId, INodePacket packet)
        {
            _packet = (NodeBuildComplete)packet;
            ClientWillDisconnect();
            _received.Set();
        }

        internal NodeBuildComplete ReceiveBuildComplete()
        {
            _received.Wait(TimeSpan.FromSeconds(5)).ShouldBeTrue();
            return _packet.ShouldNotBeNull();
        }

        public void Dispose()
        {
            Disconnect();
            _received.Dispose();
        }
    }

    private sealed class DifferentVersionHandshake(HandshakeOptions options) : Handshake(options)
    {
        public override HandshakeComponents RetrieveHandshakeComponents()
        {
            HandshakeComponents components = base.RetrieveHandshakeComponents();
            return new(
                components.Options, components.Salt, components.FileVersionMajor + 1,
                components.FileVersionMinor, components.FileVersionBuild, components.FileVersionPrivate, components.SessionId);
        }
    }

    private sealed class FailingWriteStream(Exception failure) : MemoryStream
    {
        public override void Write(byte[] buffer, int offset, int count) => throw failure;
    }
}
