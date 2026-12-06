using System.Reflection;
using System.Xml.Linq;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

using Newtonsoft.Json.Linq;

using XtremeIdiots.Portal.Repository.Abstractions.Constants.V1;
using XtremeIdiots.Portal.Repository.Abstractions.Models.V1.RulesEngine;

namespace XtremeIdiots.Portal.Server.Events.Processor.App.Tests.Infrastructure;

public class ApimPolicyTests
{
    private const string ServerId = "11111111-1111-1111-1111-111111111111";
    private const string OtherServerId = "22222222-2222-2222-2222-222222222222";
    private const string Nonce = "33333333-3333-3333-3333-333333333333";
    private const string LegacyId = "fc699b4d-35a6-44da-a837-068dbd56095d";
    private static readonly Func<GatewayContext, int> Validate = CompileValidation(allowLegacy: false);
    private static readonly Func<GatewayContext, int> ValidateWithLegacy = CompileValidation(allowLegacy: true);
    private static readonly XElement AcceptedResponse = ReadEventPolicy().Descendants("return-response")
        .Single(element => (string?)element.Element("set-status")?.Attribute("code") == "202");
    private static readonly Func<GatewayContext, string> Receipt =
        CompileExpression<string>(AcceptedResponse.Element("set-body")!.Value);
    private static readonly Func<GatewayContext, bool> ServiceBusAccepted =
        CompileExpression<bool>(AcceptedResponse.Parent!.Attribute("condition")!.Value);

    [Theory]
    [InlineData("player-connected")]
    [InlineData("player-disconnected")]
    [InlineData("chat-message")]
    [InlineData("server-connected")]
    [InlineData("map-change")]
    [InlineData("server-status")]
    [InlineData("playtime-observation")]
    [InlineData("ban-file-changed")]
    [InlineData("player-ip-resolved")]
    public void Events_CheckEveryEnvelopeBeforeForwarding(string queue)
    {
        var context = Context($"post-events-{queue}", $"[{Event(ServerId)},{Event(ServerId)}]");
        Assert.Equal(0, Validate(context));
        context.Request.Body = new($"[{Event(ServerId)},{Event(OtherServerId)}]");
        Assert.Equal(403, Validate(context));
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[]")]
    [InlineData("[null]")]
    [InlineData(/*lang=json,strict*/ """[{"gameType":"CallOfDuty4x"}]""")]
    [InlineData(/*lang=json,strict*/ """[{"serverId":42,"gameType":"CallOfDuty4x"}]""")]
    [InlineData(/*lang=json,strict*/ """[{"serverId":"not-a-guid","gameType":"CallOfDuty4x"}]""")]
    [InlineData(/*lang=json,strict*/ """[{"serverId":"00000000-0000-0000-0000-000000000000","gameType":"CallOfDuty4x"}]""")]
    [InlineData(/*lang=json,strict*/ """[{"serverId":"11111111111111111111111111111111","gameType":"CallOfDuty4x"}]""")]
    [InlineData(/*lang=json,strict*/ """[{"serverId":"11111111-1111-1111-1111-111111111111"}]""")]
    public void Events_RejectMissingOrMalformedIdentity(string body) =>
        Assert.Equal(400, Validate(Context("post-events-chat-message", body)));

    [Theory]
    [InlineData("evaluate")]
    [InlineData("outcomes")]
    [InlineData("poll")]
    public void Rules_RejectCrossServerRootAndNestedIdentities(string operation)
    {
        var request = JObject.Parse($$"""{"gameServerId":"{{ServerId}}","gameType":"CallOfDuty4x"}""");
        var context = Context($"post-rules-{operation}", request.ToString());
        Assert.Equal(0, Validate(context));

        request["gameServerId"] = OtherServerId;
        context.Request.Body = new(request.ToString());
        Assert.Equal(403, Validate(context));

        request["gameServerId"] = ServerId;
        request["claim"] = JObject.Parse($$$"""{"command":{"gameServerId":"{{{OtherServerId}}}"}}""");
        context.Request.Body = new(request.ToString());
        Assert.Equal(403, Validate(context));
        request["claim"]!["command"]!["gameServerId"] = null;
        context.Request.Body = new(request.ToString());
        Assert.Equal(400, Validate(context));
    }

    [Fact]
    public void CurrentRulesDtoShapesRemainCompatible()
    {
        var serverId = Guid.Parse(ServerId);
        object[] requests =
        [
            new RuleTriggerEnvelope { GameServerId = serverId, GameType = GameType.CallOfDuty4x },
            new RuleActionResult { GameServerId = serverId, Outcome = RuleActionExecutionOutcome.Applied },
            new RulePollRequest { GameServerId = serverId }
        ];
        string[] operations = ["evaluate", "outcomes", "poll"];
        for (var index = 0; index < requests.Length; index++)
        {
            var body = Newtonsoft.Json.JsonConvert.SerializeObject(requests[index]);
            var context = Context($"post-rules-{operations[index]}", body);
            Assert.Equal(0, Validate(context));
            context.Subscription = new($"cod4x-server-{OtherServerId}");
            Assert.Equal(403, Validate(context));
            context.Subscription = new($"cod4x-server-{ServerId}");
            context.Request.Body = new("{}");
            Assert.Equal(400, Validate(context));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("master")]
    [InlineData("unrelated")]
    [InlineData("server-11111111-1111-1111-1111-111111111111")]
    [InlineData("cod4x-server-00000000-0000-0000-0000-000000000000")]
    [InlineData("cod4x-server-AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA")]
    [InlineData("cod4x-server-11111111111111111111111111111111")]
    [InlineData("cod4x-server-11111111-1111-1111-1111-111111111111-extra")]
    public void UnboundSubscriptionsCannotSpoofTrustedHeaders(string? subscriptionId)
    {
        var context = Context("post-events-chat-message", $"[{Event(ServerId)}]");
        context.Subscription = subscriptionId is null ? null : new(subscriptionId);
        context.Request.Headers["X-Portal-GameServerId"] = [ServerId];
        Assert.Equal(403, Validate(context));
    }

    [Fact]
    public void LegacyExceptionIsExplicitExactAndStillValidatesIdentitiesAndGameScope()
    {
        var context = Context("post-events-chat-message", $"[{Event(OtherServerId)}]");
        context.Subscription = new(LegacyId);
        Assert.Equal(403, Validate(context));
        Assert.Equal(0, ValidateWithLegacy(context));
        context.Subscription = new("another-shared-subscription");
        Assert.Equal(403, ValidateWithLegacy(context));
        context.Subscription = new(LegacyId);
        context.Request.Body = new("[{}]");
        Assert.Equal(400, ValidateWithLegacy(context));
        context.Request.Body = new($"[{Event(OtherServerId).Replace("CallOfDuty4x", "CallOfDuty4")}]");
        Assert.Equal(403, ValidateWithLegacy(context));
    }

    [Fact]
    public void CaseAliasesCannotSelectDifferentIdentitiesAcrossSerializers()
    {
        var context = Context("post-events-chat-message",
            $$"""[{"ServerId":"{{ServerId}}","serverId":"{{OtherServerId}}","GameType":"CallOfDuty4x"}]""");
        Assert.Equal(400, Validate(context));
        context.Request.Body = new($$"""[{"ServerId":"{{ServerId}}","GameType":"CallOfDuty4x"}]""");
        Assert.Equal(0, Validate(context));
    }

    [Theory]
    [InlineData(/*lang=json,strict*/ """[{"serverId":"22222222-2222-2222-2222-222222222222","serverId":"11111111-1111-1111-1111-111111111111","gameType":"CallOfDuty4x"}]""")]
    [InlineData(/*lang=json,strict*/ """[{"serverId":"11111111-1111-1111-1111-111111111111","server\u0049d":"11111111-1111-1111-1111-111111111111","gameType":"CallOfDuty4x"}]""")]
    [InlineData(/*lang=json,strict*/ """[{"serverId":"11111111-1111-1111-1111-111111111111","gameType":"CallOfDuty4x","metadata":{"gameServerId":"22222222-2222-2222-2222-222222222222","gameServerId":"11111111-1111-1111-1111-111111111111"}}]""")]
    [InlineData(/*lang=json,strict*/ """[{"serverId":"11111111-1111-1111-1111-111111111111","gameType":"CallOfDuty4","gameType":"CallOfDuty4x"}]""")]
    public void RawDuplicateNamesAreRejectedBeforeParsingLosesThem(string body) =>
        Assert.Equal(400, Validate(Context("post-events-chat-message", body)));

    [Fact]
    public void JsonStringsAndSeparateObjectScopesDoNotCauseFalseDuplicateRejections()
    {
        var body = $$"""
            [{"serverId":"{{ServerId}}","gameType":"CallOfDuty4x",
              "message":"braces {} [] colon: comma, escaped quote \" and slash \\ and unicode \u0049",
              "players":[{"username":"one"},{"username":"two"}],
              "values":[true,false,null,-42,0.5,1e-3]}]
            """;
        Assert.Equal(0, Validate(Context("post-events-chat-message", body)));
    }

    [Theory]
    [InlineData("callofduty4x")]
    [InlineData("CALLOFDUTY4X")]
    [InlineData("CallOfDuty4")]
    public void NoncanonicalGameTypeCannotReceiveAcceptance(string gameType) =>
        Assert.Equal(403, Validate(Context("post-events-player-connected",
            $"[{Event(ServerId).Replace("CallOfDuty4x", gameType)}]")));

    [Theory]
    [InlineData(" ", "")]
    [InlineData("", " ")]
    [InlineData(" ", " ")]
    public void PaddedServerGuidsAreMalformedAtEveryIdentityLevel(string prefix, string suffix)
    {
        var paddedServerId = prefix + ServerId + suffix;
        Assert.Equal(400, Validate(Context("post-events-player-connected", $"[{Event(paddedServerId)}]")));
        Assert.Equal(400, Validate(Context("post-rules-poll", $$"""{"gameServerId":"{{paddedServerId}}"}""")));
        Assert.Equal(400, Validate(Context("post-rules-outcomes",
            $$$"""{"gameServerId":"{{{ServerId}}}","claim":{"gameServerId":"{{{paddedServerId}}}"}}""")));
    }

    [Theory]
    [InlineData("CallOfDuty4x", 0)]
    [InlineData("24", 0)]
    [InlineData("CallOfDuty4", 403)]
    [InlineData("", 403)]
    public void BanReadsAreLimitedToCod4x(string gameType, int expected)
    {
        var context = Context("get-active-bans");
        context.Request.Url.Query["gameType"] = [gameType];
        Assert.Equal(expected, Validate(context));
    }

    [Theory]
    [InlineData("filter", "All")]
    [InlineData("order", "CreatedAsc")]
    [InlineData("playerId", OtherServerId)]
    [InlineData("GameType", "CallOfDuty4")]
    [InlineData("skipEntries", "-1")]
    [InlineData("takeEntries", "0")]
    [InlineData("takeEntries", "invalid")]
    [InlineData("takeEntries", "2147483648")]
    public void BanReadsRejectScopeOverridesAndMalformedPagination(string key, string value)
    {
        var context = Context("get-active-bans");
        context.Request.Url.Query["gameType"] = ["CallOfDuty4x"];
        context.Request.Url.Query[key] = [value];
        Assert.Equal(400, Validate(context));
    }

    [Fact]
    public void BanReadsRejectMissingAndRepeatedQueryValues()
    {
        var context = Context("get-active-bans");
        Assert.Equal(400, Validate(context));
        context.Request.Url.Query["gameType"] = ["CallOfDuty4x", "CallOfDuty4"];
        Assert.Equal(400, Validate(context));
        context.Request.Url.Query["gameType"] = ["CallOfDuty4x"];
        context.Request.Url.Query["skipEntries"] = ["0"];
        context.Request.Url.Query["takeEntries"] = ["100"];
        Assert.Equal(0, Validate(context));
    }

    [Theory]
    [InlineData("")]
    [InlineData("bad")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    [InlineData("AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA")]
    [InlineData("11111111111111111111111111111111")]
    public void BothCredentialHeadersMustBeCanonicalNonemptyGuids(string value)
    {
        var context = Context("post-events-server-connected", $"[{Event(ServerId)}]");
        context.Request.Headers["X-Portal-Credential-Rotation-Id"] = [value];
        context.Request.Headers["X-Portal-Credential-Nonce"] = [Nonce];
        Assert.Equal(400, Validate(context));
        context.Request.Headers["X-Portal-Credential-Rotation-Id"] = [OtherServerId];
        context.Request.Headers["X-Portal-Credential-Nonce"] = [value];
        Assert.Equal(400, Validate(context));
        context.Request.Headers["X-Portal-Credential-Nonce"] = [Nonce, Nonce];
        Assert.Equal(400, Validate(context));
        context.Request.Headers["X-Portal-Credential-Nonce"] = [Nonce];
        context.Request.Headers["X-Portal-Credential-Rotation-Id"] = [OtherServerId, OtherServerId];
        Assert.Equal(400, Validate(context));
    }

    [Fact]
    public void MissingCredentialHeaderPartnerIsRejected()
    {
        var context = Context("post-events-server-connected", $"[{Event(ServerId)}]");
        context.Request.Headers["X-Portal-Credential-Rotation-Id"] = [OtherServerId];
        Assert.Equal(400, Validate(context));
        context.Request.Headers.Remove("X-Portal-Credential-Rotation-Id");
        context.Request.Headers["X-Portal-Credential-Nonce"] = [Nonce];
        Assert.Equal(400, Validate(context));
    }

    [Fact]
    public void ReceiptUsesOnlyAuthenticatedIdentityAndMatchedKey()
    {
        var context = Context("post-events-server-connected", $"[{Event(ServerId)}]");
        context.Subscription = new($"cod4x-server-{ServerId}", "fresh-primary-key");
        context.Request.Headers["X-Portal-Credential-Rotation-Id"] = [OtherServerId];
        context.Request.Headers["X-Portal-Credential-Nonce"] = [Nonce];
        context.Request.Headers["X-Portal-GameServerId"] = [OtherServerId];
        context.Request.Headers["X-Portal-Key-Sha256"] = [new string('0', 64)];
        context.Request.Headers["X-Portal-Receipt-Mac"] = [new string('0', 64)];
        context.Request.Headers["Ocp-Apim-Subscription-Key"] = ["spoofed"];
        Assert.Equal(0, Validate(context));
        var receipt = JObject.Parse(Receipt(context))["credentialReceipt"]!;
        Assert.Equal(6, ((JObject)receipt).Count);
        Assert.Equal(2, (int?)receipt["protocolVersion"]);
        Assert.Equal(ServerId, (string?)receipt["gameServerId"]);
        Assert.Equal(context.Subscription.Id, (string?)receipt["subscriptionId"]);
        Assert.Equal(OtherServerId, (string?)receipt["rotationId"]);
        Assert.Equal(Nonce, (string?)receipt["nonce"]);
        Assert.Equal("587db95429678643b0c5deb200bca3b7fe0edd97a9d01bcbb2267de970385bc0",
            (string?)receipt["receiptMac"]);
        Assert.DoesNotContain(context.Subscription.Key, Receipt(context));
        context.Subscription = context.Subscription with { Key = "fresh-secondary-key" };
        Assert.NotEqual((string?)receipt["receiptMac"], (string?)JObject.Parse(Receipt(context))["credentialReceipt"]!["receiptMac"]);
        context.Subscription = context.Subscription with { Key = "fresh-primary-key" };
        context.Request.Headers["X-Portal-Credential-Nonce"] = [OtherServerId];
        Assert.NotEqual((string?)receipt["receiptMac"], (string?)JObject.Parse(Receipt(context))["credentialReceipt"]!["receiptMac"]);
        context.Request.Headers["X-Portal-Credential-Nonce"] = [Nonce];
        context.Request.Headers["X-Portal-Credential-Rotation-Id"] = [ServerId];
        Assert.NotEqual((string?)receipt["receiptMac"], (string?)JObject.Parse(Receipt(context))["credentialReceipt"]!["receiptMac"]);
        context.Request.Headers["X-Portal-Credential-Rotation-Id"] = [OtherServerId];
        context.Subscription = context.Subscription with { Id = $"cod4x-server-{OtherServerId}" };
        Assert.NotEqual((string?)receipt["receiptMac"], (string?)JObject.Parse(Receipt(context))["credentialReceipt"]!["receiptMac"]);
    }

    [Fact]
    public void LegacyAndMissingRotationHeaderNeverProduceProof()
    {
        var context = Context("post-events-server-connected", $"[{Event(ServerId)}]");
        Assert.Equal(0, Validate(context));
        Assert.Empty(Receipt(context));
        context.Request.Headers["X-Portal-Credential-Rotation-Id"] = [OtherServerId];
        context.Request.Headers["X-Portal-Credential-Nonce"] = [Nonce];
        context.Subscription = new(LegacyId);
        Assert.Equal(0, ValidateWithLegacy(context));
        Assert.Empty(Receipt(context));
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(201, true)]
    [InlineData(202, true)]
    [InlineData(299, true)]
    [InlineData(300, false)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(500, false)]
    public void ReceiptIsReachableOnlyAfterServiceBusAcceptance(int status, bool expected)
    {
        var context = Context("post-events-server-connected", $"[{Event(ServerId)}]");
        context.Variables["serviceBusResponse"] = new GatewayResponse(status);
        Assert.Equal(expected, ServiceBusAccepted(context));
        Assert.DoesNotContain(ReadEventPolicy().Descendants("return-response"), element =>
            (string?)element.Element("set-status")?.Attribute("code") != "202" &&
            element.Value.Contains("credentialReceipt", StringComparison.Ordinal));
    }

    private static XDocument ReadEventPolicy()
    {
        var terraform = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Configuration", "api_management_ingest.tf"));
        var start = terraform.IndexOf("<policies>", StringComparison.Ordinal);
        var end = terraform.IndexOf("</policies>", start, StringComparison.Ordinal) + "</policies>".Length;
        return XDocument.Parse(terraform[start..end]);
    }

    private static string Event(string serverId) =>
        $$"""{"serverId":"{{serverId}}","gameType":"CallOfDuty4x"}""";

    private static GatewayContext Context(string operation, string? body = null) => new()
    {
        Subscription = new($"cod4x-server-{ServerId}"),
        Operation = new(operation),
        Request = new() { Body = body is null ? null : new(body) }
    };

    // Compile the deployed expression itself, not a second implementation of the authorization rules.
    private static Func<GatewayContext, int> CompileValidation(bool allowLegacy)
    {
        var template = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Configuration", "cod4x_ingress.xml.tftpl"))
            .Replace("${allow_legacy_subscription}", allowLegacy ? "true" : "false")
            .Replace("${legacy_subscription_id}", LegacyId);
        var policy = XDocument.Parse(template);
        var expression = policy.Descendants("set-variable").Single().Attribute("value")!.Value;
        return CompileExpression<int>(expression);
    }

    private static Func<GatewayContext, T> CompileExpression<T>(string expression)
    {
        var body = expression.StartsWith("@{", StringComparison.Ordinal) ? expression[1..] : "{ return " + expression[1..] + "; }";
        var source = $$"""
            using System;
            using System.Linq;
            using XtremeIdiots.Portal.Server.Events.Processor.App.Tests.Infrastructure;
            using IResponse = XtremeIdiots.Portal.Server.Events.Processor.App.Tests.Infrastructure.ApimPolicyTests.GatewayResponse;
            public static class CompiledPolicy
            {
                public static {{typeof(T).FullName}} Validate(ApimPolicyTests.GatewayContext context)
                {{body}}
            }
            """;
        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(JObject).Assembly.Location)
            .Append(typeof(ApimPolicyTests).Assembly.Location)
            .Distinct()
            .Select(path => MetadataReference.CreateFromFile(path));
        var compilation = CSharpCompilation.Create($"Policy_{Guid.NewGuid():N}",
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp7))],
            references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var assembly = new MemoryStream();
        var result = compilation.Emit(assembly);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics.Where(item => item.Severity == DiagnosticSeverity.Error)));
        return Assembly.Load(assembly.ToArray()).GetType("CompiledPolicy")!.GetMethod("Validate")!
            .CreateDelegate<Func<GatewayContext, T>>();
    }

    public sealed class GatewayContext
    {
        public Subscription? Subscription { get; set; }
        public required Operation Operation { get; init; }
        public required Request Request { get; init; }
        public Dictionary<string, object> Variables { get; } = [];
    }

    public sealed record Subscription(string Id, string Key = "matched-key");
    public sealed record Operation(string Id);
    public sealed record GatewayResponse(int StatusCode);

    public sealed class Request
    {
        public Body? Body { get; set; }
        public Url Url { get; } = new();
        public Dictionary<string, string[]> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    }

    public sealed record Body(string Value)
    {
        public T As<T>(bool preserveContent) => (T)(object)Value;
    }

    public sealed class Url
    {
        public Dictionary<string, string[]> Query { get; } = [];
    }

    [Fact]
    public void IngestPolicy_EnclosesIfBodiesInBlocks()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Configuration", "api_management_ingest.tf");
        var lines = File.ReadAllLines(path);
        var conditions = lines
            .Select((line, index) => (Line: line.Trim(), Index: index))
            .Where(item => item.Line.StartsWith("if (", StringComparison.Ordinal))
            .ToList();

        Assert.NotEmpty(conditions);
        foreach (var condition in conditions)
        {
            Assert.EndsWith(")", condition.Line);
            Assert.Equal("{", lines[condition.Index + 1].Trim());
        }
    }
}
