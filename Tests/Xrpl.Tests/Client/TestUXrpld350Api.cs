using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Xrpl.Client;
using Xrpl.Client.Exceptions;
using Xrpl.Client.Json;
using Xrpl.Models.Methods;
using Xrpl.Tests;

namespace XrplTests.Xrpl.Client;

/// <summary>
/// The xrpld 3.5.0 API changes the request and result models carry: pagination of
/// <c>account_currencies</c> and <c>noripple_check</c>, <c>mpt_issuances</c> on
/// <c>subscribe</c> / <c>unsubscribe</c>, and the 1,000,000-byte WebSocket request limit.
/// </summary>
[TestClass]
public class TestUXrpld350Api
{
    private const string Account = "rJcvzBFCTcCrQdTLPZoRXJEboT9C3Wrd6H";
    private const string Marker = "F3C1A2B9A9C7D8E1F00112233445566778899AABBCCDDEEFF00112233445566,0";
    private const string MptIssuanceId = "00000001A407AF5856CCA3379B1EC94E1D2C5B99C1BE89C2";

    private static JsonObject Serialize<T>(T request) =>
        JsonNode.Parse(JsonSerializer.Serialize(request, XrplJsonOptions.Default))!.AsObject();

    [TestMethod]
    public void AccountCurrenciesRequest_CarriesLimitAndMarker()
    {
        JsonObject json = Serialize(new AccountCurrenciesRequest(Account) { Limit = 200, Marker = Marker });

        Assert.AreEqual(200, json["limit"]!.GetValue<int>());
        Assert.AreEqual(Marker, json["marker"]!.GetValue<string>());
    }

    [TestMethod]
    public void AccountCurrenciesRequest_WithoutPaging_SendsNeither()
    {
        JsonObject json = Serialize(new AccountCurrenciesRequest(Account));

        Assert.IsFalse(json.ContainsKey("limit"));
        Assert.IsFalse(json.ContainsKey("marker"));
    }

    [TestMethod]
    public void AccountCurrencies_ReadsLimitAndMarker()
    {
        string answer = $$"""{"receive_currencies":["USD"],"send_currencies":[],"validated":true,"limit":200,"marker":"{{Marker}}"}""";

        AccountCurrencies result = JsonSerializer.Deserialize<AccountCurrencies>(answer, XrplJsonOptions.Default)!;

        Assert.AreEqual(200, result.Limit);
        Assert.AreEqual(Marker, result.Marker!.ToString());
        JsonObject next = Serialize(new AccountCurrenciesRequest(Account) { Marker = result.Marker });
        Assert.AreEqual(Marker, next["marker"]!.GetValue<string>(), "the marker goes back unchanged");
    }

    [TestMethod]
    public void NoRippleCheck_PagesWithMarker()
    {
        JsonObject json = Serialize(new NoRippleCheckRequest(Account) { Limit = 10, Marker = Marker });
        Assert.AreEqual(Marker, json["marker"]!.GetValue<string>());

        string answer = $$"""{"problems":["You should clear the no ripple flag on your USD line to rLine"],"validated":true,"limit":10,"marker":"{{Marker}}"}""";
        NoRippleCheck result = JsonSerializer.Deserialize<NoRippleCheck>(answer, XrplJsonOptions.Default)!;

        Assert.AreEqual(10, result.Limit);
        Assert.AreEqual(Marker, result.Marker!.ToString());
    }

    [TestMethod]
    public void SubscribeAndUnsubscribe_CarryMptIssuances()
    {
        List<string> issuances = new List<string> { MptIssuanceId };

        JsonObject subscribe = Serialize(new SubscribeRequest { MptIssuances = issuances });
        JsonObject unsubscribe = Serialize(new UnsubscribeRequest { MptIssuances = issuances });

        Assert.AreEqual(MptIssuanceId, subscribe["mpt_issuances"]![0]!.GetValue<string>());
        Assert.AreEqual(MptIssuanceId, unsubscribe["mpt_issuances"]![0]!.GetValue<string>());
        Assert.IsFalse(Serialize(new SubscribeRequest()).ContainsKey("mpt_issuances"), "an empty list is invalidParams, so none is sent unset");
    }

    [TestMethod]
    public void MaxRequestBytes_DefaultsToTheXrpldLimit()
    {
        Assert.AreEqual(1_000_000, new XrplClient.ClientOptions().MaxRequestBytes);
    }

    /// <summary>
    /// xrpld 3.5.0 closes the WebSocket with 1009 and no reply on a message over 1,000,000 bytes,
    /// dropping every request in flight. The client refuses such a request before it is sent,
    /// with an exception that says why, and the connection keeps serving.
    /// </summary>
    [TestMethod]
    public async Task OversizedRequest_IsRefusedAndTheConnectionStays()
    {
        int port = TestUtils.GetFreePort();
        CreateMockRippled mock = new CreateMockRippled(port) { suppressOutput = true };
        mock.AddResponse("server_info", new Dictionary<string, object>
        {
            { "type", "response" },
            { "status", "success" },
            { "result", new Dictionary<string, object> { { "info", new Dictionary<string, object> { { "build_version", "test-mock" }, { "complete_ledgers", "1-1" } } } } },
        });
        Thread listener = new Thread(() => mock.Start()) { IsBackground = true };
        listener.Start();

        XrplClient client = new XrplClient($"ws://127.0.0.1:{port}", new XrplClient.ClientOptions
        {
            RequestPolicy = RequestFailurePolicy.ImmediateFail,
            UseCustomPing = false,
            ConnectionAttemptTimeout = TimeSpan.FromSeconds(5),
            ConnectionAcquisitionTimeout = TimeSpan.FromSeconds(5),
            RequestTimeout = TimeSpan.FromSeconds(5),
        });
        try
        {
            await client.Connect();

            Dictionary<string, object> oversized = new Dictionary<string, object>
            {
                ["command"] = "submit",
                ["tx_blob"] = new string('A', 1_000_001),
            };

            RequestTooLargeException refused = await Assert.ThrowsExactlyAsync<RequestTooLargeException>(() => client.Request(oversized));
            Assert.AreEqual(1_000_000, refused.MaxRequestBytes);
            Assert.IsGreaterThan(1_000_000, refused.RequestBytes);

            Assert.IsTrue(client.connection.IsConnected(), "the oversized request never left, so the connection is untouched");
            await client.ServerInfo(new ServerInfoRequest());
        }
        finally
        {
            await client.Disconnect();
            mock.Stop();
        }
    }
}
