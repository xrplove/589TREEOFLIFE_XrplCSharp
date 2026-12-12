using System.Text.Json.Serialization;

using System.Collections.Generic;

//https://github.com/XRPLF/xrpl.js/blob/main/packages/xrpl/src/models/methods/accountCurrencies.ts

namespace Xrpl.Models.Methods
{
    /// <summary>
    /// The expected response from an <see cref="AccountCurrenciesRequest"/>.
    /// </summary>
    public class AccountCurrencies : BaseMethodResult//todo rename to AccountCurrenciesResponse
    {
        /// <summary>
        /// The identifying hash of the ledger version used to retrieve this data as hex.
        /// </summary>
        [JsonPropertyName("ledger_hash")]
        public string LedgerHash { get; set; }
        /// <summary>
        /// The ledger index of the ledger version used to retrieve this data.
        /// </summary>
        [JsonPropertyName("ledger_index")]
        public int? LedgerIndex { get; set; }
        /// <summary>
        /// Array of Currency Codes for currencies that this account can receive.
        /// </summary>
        [JsonPropertyName("receive_currencies")]
        public List<string> ReceiveCurrencies { get; set; }
        /// <summary>
        /// Array of Currency Codes for currencies that this account can send.
        /// </summary>
        [JsonPropertyName("send_currencies")]
        public List<string> SendCurrencies { get; set; }
        /// <summary>
        /// If true, this data comes from a validated ledger.
        /// </summary>
        [JsonPropertyName("validated")]
        public bool Validated { get; set; }

        /// <summary>
        /// The ledger index of the open ledger the data was read from. Present instead of
        /// <c>ledger_index</c> and <c>ledger_hash</c> when the request did not name a closed ledger.
        /// </summary>
        [JsonPropertyName("ledger_current_index")]
        public uint? LedgerCurrentIndex { get; set; }

        /// <summary>
        /// The limit the server applied to this page, present when the response is paginated
        /// (rippled 3.5.0 on).
        /// </summary>
        [JsonPropertyName("limit")]
        public int? Limit { get; set; }

        /// <summary>
        /// Server-defined value indicating the response is paginated. Pass it back unchanged in
        /// <see cref="AccountCurrenciesRequest.Marker"/> to get the next page; absent on the last one.
        /// </summary>
        /// <remarks>
        /// rippled 3.5.0 pages <c>account_currencies</c> by owner directory entries, not by
        /// currencies: a page can hold none, and a currency can appear on more than one page, so
        /// merge the pages until a response has no marker. Earlier servers answer in one response.
        /// </remarks>
        [JsonPropertyName("marker")]
        public object Marker { get; set; }
    }

    /// <summary>
    /// The `account_currencies` command retrieves a list of currencies that an account can send or receive, based on its trust lines. 
    /// Expects an <see cref="AccountCurrencies"/>
    /// </summary>
    /// <code>
    /// {
    /// 	"command": "account_currencies",
    /// 	"account": "r9cZA1mLK5R5Am25ArfXFmqgNwjZgnfk59",
    /// 	"strict": true,
    /// 	"ledger_index": "validated"
    /// }
    /// </code>
    public class AccountCurrenciesRequest : BaseLedgerRequest
    {
        public AccountCurrenciesRequest(string account)
        {
            Command = "account_currencies";
            Account = account;
        }
        /// <summary>
        /// A unique identifier for the account, most commonly the account's address.
        /// </summary>
        [JsonPropertyName("account")]
        public string Account { get; set; }
        /// <summary>
        /// If true, then the account field only accepts a public key or XRP Ledger address.<br/>
        /// Otherwise, account can be a secret or passphrase (not recommended).<br/>
        /// The default is false.
        /// </summary>
        [JsonPropertyName("strict")]
        public bool? Strict { get; set; }

        /// <summary>
        /// The most owner directory entries to inspect for this page (rippled 3.5.0 on).
        /// </summary>
        /// <remarks>
        /// Counts trust lines and other directory entries, not currencies. rippled takes 10 to
        /// 10,000 and defaults to 10,000; an invalid value returns <c>invalidParams</c>. Servers
        /// before 3.5.0 ignore it.
        /// </remarks>
        [JsonPropertyName("limit")]
        public int? Limit { get; set; }

        /// <summary>
        /// The <see cref="AccountCurrencies.Marker"/> of the previous page, passed back unchanged
        /// (rippled 3.5.0 on).
        /// </summary>
        /// <remarks>
        /// To page consistently, also pass the <c>ledger_index</c> or <c>ledger_hash</c> of the
        /// first page: on <c>current</c> or <c>validated</c> a page can skip entries added since,
        /// and a marker whose entry was deleted returns <c>invalidParams</c>.
        /// </remarks>
        [JsonPropertyName("marker")]
        public object Marker { get; set; }
    }
}
