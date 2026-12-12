using System.Text.Json;

using Microsoft.VisualStudio.TestTools.UnitTesting;

using Xrpl.Client.Json;
using Xrpl.Models.Transactions;

namespace XrplTests.Xrpl.Client.Json.Converters;

/// <summary>
/// <c>book_offers</c> writes an offer's quality over the ledger's whole range: one past
/// <see cref="decimal"/> reads as null instead of failing the whole response.
/// </summary>
[TestClass]
public class TestUDecimalOrNullConverter
{
    private static Offer Read(string quality) =>
        JsonSerializer.Deserialize<Offer>("{\"quality\":" + quality + "}", XrplJsonOptions.Default);

    [TestMethod]
    public void QualityInRange_IsRead()
    {
        Assert.AreEqual(1.5m, Read("\"1.5\"").Quality);
        Assert.AreEqual(0.00001m, Read("\"1e-05\"").Quality);
        Assert.AreEqual(2m, Read("2").Quality);
    }

    [TestMethod]
    public void QualityBeyondDecimal_IsNull()
    {
        Assert.IsNull(Read("\"9e95\"").Quality);
        Assert.IsNull(Read("null").Quality);
    }
}
