using System.Net;

using Microsoft.Azure.Functions.Worker;
using Microsoft.Extensions.Logging;

using Moq;

using MX.Api.Client;
using MX.Observability.ApplicationInsights.Auditing;
using MX.Observability.ApplicationInsights.Auditing.Models;

using XtremeIdiots.Portal.Repository.Abstractions.Interfaces.V1;
using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.RulesEngine;
using XtremeIdiots.Portal.Repository.Api.Client.V1;
using XtremeIdiots.Portal.Server.Events.Abstractions.V1.Events;
using XtremeIdiots.Portal.Server.Events.Processor.App.Functions;

using EventRuntime = XtremeIdiots.Portal.Server.Events.Abstractions.V1.Events.RuleRuntimeDescriptor;

using static XtremeIdiots.Portal.Server.Events.Processor.App.Tests.ServiceBusTestHelpers;

namespace XtremeIdiots.Portal.Server.Events.Processor.App.Tests.Functions;

public class PlayerDisconnectedProcessorTests
{
    private readonly Mock<IRepositoryApiClient> _repository = new();
    private readonly Mock<IRuleConnectionBindingsApi> _bindings = new();
    private readonly Mock<IAuditLogger> _audit = new();
    private readonly Mock<FunctionContext> _context = new();
    private readonly PlayerDisconnectedProcessor _sut;

    public PlayerDisconnectedProcessorTests()
    {
        var versionedBindings = new Mock<IVersionedRuleConnectionBindingsApi>();
        versionedBindings.Setup(x => x.V1).Returns(_bindings.Object);
        _repository.Setup(x => x.RuleConnectionBindings).Returns(versionedBindings.Object);
        _sut = new PlayerDisconnectedProcessor(
            Mock.Of<ILogger<PlayerDisconnectedProcessor>>(), _audit.Object, _repository.Object);
    }

    [Fact]
    public async Task ValidEvent_ForwardsDisconnectEvidenceBeforeAuditing()
    {
        var evt = CreateEvent();
        using var cancellation = new CancellationTokenSource();
        _context.Setup(x => x.CancellationToken).Returns(cancellation.Token);
        RuleConnectionStatusSnapshotDto? observed = null;
        _bindings.Setup(x => x.ObserveSnapshot(evt.ServerId, It.IsAny<RuleConnectionStatusSnapshotDto>(), cancellation.Token))
            .Callback<Guid, RuleConnectionStatusSnapshotDto, CancellationToken>((_, snapshot, _) => observed = snapshot)
            .ReturnsAsync(SuccessResult(new RuleConnectionStatusSnapshotResultDto
            {
                SnapshotId = evt.SnapshotId!.Value,
                SequenceId = (long)evt.Sequence!.Value
            }));
        _audit.Setup(x => x.LogAudit(It.IsAny<AuditEvent>())).Callback(() => Assert.NotNull(observed));

        await _sut.ProcessPlayerDisconnected(CreateMessage(evt), _context.Object);

        var snapshot = Assert.IsType<RuleConnectionStatusSnapshotDto>(observed);
        Assert.Equal(evt.ServerId, snapshot.GameServerId);
        Assert.Equal(evt.SnapshotId, snapshot.SnapshotId);
        Assert.Equal((long)evt.Sequence!.Value, snapshot.SequenceId);
        Assert.Equal(evt.ObservedAtUtc, snapshot.ObservedAtUtc);
        Assert.Equal(evt.Runtime!.InstanceId, snapshot.Runtime.InstanceId);
        var player = Assert.Single(snapshot.Players);
        Assert.Equal(RuleConnectionState.Disconnected, player.State);
        Assert.Equal(evt.PlayerGuid, player.PlayerGuid);
        Assert.Equal(evt.SlotId, player.SlotId);
        Assert.Equal(evt.ConnectionId, player.ConnectionId);
        Assert.Equal(evt.ConnectionGeneration, player.ConnectionGeneration);
        _bindings.Verify(x => x.ObserveSnapshot(evt.ServerId, It.IsAny<RuleConnectionStatusSnapshotDto>(), cancellation.Token), Times.Once);
        _audit.Verify(x => x.LogAudit(It.Is<AuditEvent>(a => a.EventName == "PlayerDisconnected")), Times.Once);
    }

    [Fact]
    public async Task LegacyEvent_WithoutEvidenceStillAuditsWithoutRepositoryWrite()
    {
        var evt = CreateEvent(includeEvidence: false);

        await _sut.ProcessPlayerDisconnected(CreateMessage(evt), _context.Object);

        _repository.Verify(x => x.RuleConnectionBindings, Times.Never);
        _audit.Verify(x => x.LogAudit(It.Is<AuditEvent>(a => a.EventName == "PlayerDisconnected")), Times.Once);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("{bad json")]
    public async Task InvalidMessage_DoesNotWriteOrAudit(string json)
    {
        await _sut.ProcessPlayerDisconnected(CreateMessage(json), _context.Object);

        _repository.Verify(x => x.RuleConnectionBindings, Times.Never);
        _audit.Verify(x => x.LogAudit(It.IsAny<AuditEvent>()), Times.Never);
    }

    [Fact]
    public async Task RepositoryFailure_PropagatesWithoutAuditing()
    {
        var evt = CreateEvent();
        var failure = new ApiHttpRequestException("Repository unavailable", HttpStatusCode.InternalServerError, null);
        _bindings.Setup(x => x.ObserveSnapshot(It.IsAny<Guid>(), It.IsAny<RuleConnectionStatusSnapshotDto>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(failure);

        var actual = await Assert.ThrowsAsync<ApiHttpRequestException>(() =>
            _sut.ProcessPlayerDisconnected(CreateMessage(evt), _context.Object));

        Assert.Same(failure, actual);
        _audit.Verify(x => x.LogAudit(It.IsAny<AuditEvent>()), Times.Never);
    }

    private static PlayerDisconnectedEvent CreateEvent(bool includeEvidence = true)
    {
        var observed = DateTimeOffset.UtcNow;
        return new PlayerDisconnectedEvent
        {
            EventGeneratedUtc = observed.UtcDateTime,
            EventPublishedUtc = observed.UtcDateTime,
            ServerId = Guid.NewGuid(),
            GameType = "CallOfDuty4",
            SequenceId = 42,
            PlayerGuid = "player-guid",
            Username = "Player",
            SlotId = 4,
            ConnectionId = Guid.NewGuid(),
            ConnectionGeneration = 3,
            SnapshotId = includeEvidence ? Guid.NewGuid() : null,
            Sequence = includeEvidence ? 42UL : null,
            ObservedAtUtc = includeEvidence ? observed : null,
            Runtime = includeEvidence ? new EventRuntime
            {
                Id = "server-agent",
                Version = "1.0",
                InstanceId = Guid.NewGuid(),
                StartedAtUtc = observed.AddHours(-1)
            } : null
        };
    }
}
