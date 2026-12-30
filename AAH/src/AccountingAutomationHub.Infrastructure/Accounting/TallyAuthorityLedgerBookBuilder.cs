using System.Globalization;
using System.Text;
using System.Xml.Linq;
using AccountingAutomationHub.Domain.Accounting;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Domain.Tally;
using AccountingAutomationHub.Infrastructure.Tally;

namespace AccountingAutomationHub.Infrastructure.Accounting;

/// <summary>
/// Builds exact Tally-authoritative Ledger totals and voucher movements directly from
/// Tally synced Masters (OpeningBalance + Group hierarchy) and TallyVoucherXmlAuthority
/// (every synced Tally voucher including Tally-only entries and direct Tally edits).
/// </summary>
public static class TallyAuthorityLedgerBookBuilder
{
    private const decimal Tolerance = 0.005m;

    public sealed class TallyAuthorityLedgerBook
    {
        private readonly Dictionary<string, LedgerTotalSnapshot> _snapshotsByName;
        private readonly Dictionary<string, string> _identityToName;
        private readonly Dictionary<string, IReadOnlyList<LedgerMovementDetail>> _movementsByName;

        public TallyAuthorityLedgerBook(
            long clientId,
            string financialYear,
            string companyName,
            int voucherCount,
            IReadOnlyList<LedgerTotalSnapshot> snapshots,
            Dictionary<string, IReadOnlyList<LedgerMovementDetail>> movementsByName)
        {
            ClientId = clientId;
            FinancialYear = financialYear;
            CompanyName = companyName;
            VoucherCount = voucherCount;
            Snapshots = snapshots;
            _snapshotsByName = new Dictionary<string, LedgerTotalSnapshot>(StringComparer.OrdinalIgnoreCase);
            _identityToName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var snapshot in snapshots)
            {
                _snapshotsByName[snapshot.LedgerName] = snapshot;
                var id = TallyMasterIdentity.Key(snapshot.LedgerName);
                if (id.Length > 0 && !_identityToName.ContainsKey(id))
                    _identityToName[id] = snapshot.LedgerName;
            }
            _movementsByName = movementsByName;
        }

        public long ClientId { get; }
        public string FinancialYear { get; }
        public string CompanyName { get; }
        public int VoucherCount { get; }
        public IReadOnlyList<LedgerTotalSnapshot> Snapshots { get; }

        public LedgerTotalSnapshot? Get(string? ledgerName)
        {
            var canonical = ResolveName(ledgerName);
            return canonical.Length > 0 && _snapshotsByName.TryGetValue(canonical, out var snap)
                ? snap
                : null;
        }

        public IReadOnlyList<LedgerMovementDetail> GetMovements(string? ledgerName)
        {
            var canonical = ResolveName(ledgerName);
            return canonical.Length > 0 && _movementsByName.TryGetValue(canonical, out var list)
                ? list
                : Array.Empty<LedgerMovementDetail>();
        }

        private string ResolveName(string? ledgerName)
        {
            var name = ledgerName?.Trim() ?? string.Empty;
            if (name.Length == 0) return string.Empty;
            if (_snapshotsByName.ContainsKey(name)) return name;
            var id = TallyMasterIdentity.Key(name);
            return id.Length > 0 && _identityToName.TryGetValue(id, out var canonical)
                ? canonical
                : string.Empty;
        }
    }

    public static TallyAuthorityLedgerBook Build(
        long clientId,
        string financialYear,
        string companyName,
        IReadOnlyList<MasterRecord> masters,
        IReadOnlyList<TallyVoucherXmlSnapshot> vouchers)
    {
        var (fromDate, toDate) = FinancialYearRange(financialYear);
        var ledgers = new Dictionary<string, Accumulator>(StringComparer.OrdinalIgnoreCase);
        var identityIndex = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var group in (masters ?? Array.Empty<MasterRecord>())
                     .Where(item => item.Type.Equals("Ledger", StringComparison.OrdinalIgnoreCase) &&
                                    !item.IsArchived &&
                                    !string.IsNullOrWhiteSpace(item.Name))
                     .GroupBy(item => item.Name.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var authority = group
                .OrderByDescending(item => (item.Source ?? string.Empty).Contains("Tally", StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(item => item.OpeningBalance.HasValue)
                .ThenBy(item => item.PersistentId)
                .First();
            var name = authority.Name.Trim();
            ledgers[name] = new Accumulator(name, authority.Parent?.Trim() ?? string.Empty, authority.OpeningBalance ?? 0m);
            var id = TallyMasterIdentity.Key(name);
            if (id.Length > 0 && !identityIndex.ContainsKey(id))
                identityIndex[id] = name;
        }

        var parsedVoucherCount = 0;
        var seenVoucherKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var snapshot in vouchers ?? Array.Empty<TallyVoucherXmlSnapshot>())
        {
            if (snapshot is null || string.IsNullOrWhiteSpace(snapshot.OriginalXml))
                continue;

            var voucherKey = !string.IsNullOrWhiteSpace(snapshot.MasterId)
                ? $"MID:{snapshot.MasterId.Trim()}"
                : !string.IsNullOrWhiteSpace(snapshot.Guid)
                    ? $"GUID:{snapshot.Guid.Trim()}"
                    : string.Empty;
            if (voucherKey.Length > 0 && !seenVoucherKeys.Add(voucherKey))
                continue;

            XElement? root;
            try
            {
                var cleaned = StripInvalidXmlChars(snapshot.OriginalXml);
                root = XDocument.Parse(cleaned, LoadOptions.None).Root;
            }
            catch
            {
                continue;
            }

            if (root is null) continue;
            if (IsYes(ElementText(root, "ISCANCELLED")) || IsYes(ElementText(root, "ISOPTIONAL")))
                continue;

            var voucherDate = ParseTallyDate(ElementText(root, "DATE"))
                              ?? snapshot.VoucherDate?.Date
                              ?? fromDate;
            if (voucherDate < fromDate || voucherDate > toDate)
                continue;

            var voucherType = FirstNonEmpty(ElementText(root, "VOUCHERTYPENAME"), snapshot.VoucherType);
            var voucherNumber = ElementText(root, "VOUCHERNUMBER");
            var reference = ElementText(root, "REFERENCE");
            var narration = ElementText(root, "NARRATION");
            var partyLedger = ElementText(root, "PARTYLEDGERNAME");

            // In Tally XML, vouchers with direct ALLLEDGERENTRIES.LIST already include all
            // accounting lines (including inventory allocations). Only read LEDGERENTRIES.LIST +
            // inventory ACCOUNTINGALLOCATIONS.LIST when ALLLEDGERENTRIES.LIST is absent.
            var allLedgerEntries = root.Elements("ALLLEDGERENTRIES.LIST").ToList();
            List<XElement> rawLines;
            if (allLedgerEntries.Count > 0)
            {
                rawLines = allLedgerEntries;
            }
            else
            {
                rawLines = root.Elements("LEDGERENTRIES.LIST").ToList();
                foreach (var inv in root.Elements("ALLINVENTORYENTRIES.LIST")
                             .Concat(root.Elements("INVENTORYENTRIES.LIST")))
                {
                    rawLines.AddRange(inv.Elements("ACCOUNTINGALLOCATIONS.LIST"));
                }
            }

            var voucherLines = new List<(string LedgerName, decimal Debit, decimal Credit)>(rawLines.Count);
            foreach (var line in rawLines)
            {
                var rawLedger = ElementText(line, "LEDGERNAME");
                if (rawLedger.Length == 0) continue;
                if (!TryParseDecimal(ElementText(line, "AMOUNT"), out var signedAmount)) continue;
                if (Math.Abs(signedAmount) <= Tolerance) continue;

                var canonical = CanonicalLedgerName(ledgers, identityIndex, rawLedger);
                // In Tally XML, negative AMOUNT = Debit and positive AMOUNT = Credit.
                var debit = signedAmount < 0m ? Round(Math.Abs(signedAmount)) : 0m;
                var credit = signedAmount > 0m ? Round(Math.Abs(signedAmount)) : 0m;
                voucherLines.Add((canonical, debit, credit));
            }

            if (voucherLines.Count == 0) continue;
            parsedVoucherCount++;

            var masterTag = string.IsNullOrWhiteSpace(snapshot.MasterId) ? parsedVoucherCount.ToString(CultureInfo.InvariantCulture) : snapshot.MasterId.Trim();
            for (var i = 0; i < voucherLines.Count; i++)
            {
                var (ledgerName, debit, credit) = voucherLines[i];
                if (!ledgers.TryGetValue(ledgerName, out var acc))
                {
                    acc = new Accumulator(ledgerName, string.Empty, 0m);
                    ledgers[ledgerName] = acc;
                    var id = TallyMasterIdentity.Key(ledgerName);
                    if (id.Length > 0 && !identityIndex.ContainsKey(id))
                        identityIndex[id] = ledgerName;
                }

                var particulars = partyLedger;
                if (particulars.Length == 0 || particulars.Equals(ledgerName, StringComparison.OrdinalIgnoreCase))
                {
                    particulars = string.Join(", ",
                        voucherLines
                            .Select(x => x.LedgerName)
                            .Where(x => !x.Equals(ledgerName, StringComparison.OrdinalIgnoreCase))
                            .Distinct(StringComparer.OrdinalIgnoreCase)
                            .Take(3));
                }

                acc.Movements.Add(new RawMovement(
                    voucherDate,
                    debit,
                    credit,
                    $"TALLY|MID:{masterTag}|{voucherDate:yyyyMMdd}|{i}",
                    voucherType,
                    voucherNumber,
                    reference,
                    particulars,
                    narration));
            }
        }

        var snapshots = new List<LedgerTotalSnapshot>(ledgers.Count);
        var movementsByName = new Dictionary<string, IReadOnlyList<LedgerMovementDetail>>(StringComparer.OrdinalIgnoreCase);

        foreach (var acc in ledgers.Values.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase))
        {
            acc.Movements.Sort(static (left, right) =>
            {
                var dateCompare = left.Date.CompareTo(right.Date);
                return dateCompare != 0
                    ? dateCompare
                    : string.Compare(left.SourceKey, right.SourceKey, StringComparison.OrdinalIgnoreCase);
            });

            var running = acc.OpeningBalance;
            decimal totalDebit = 0m;
            decimal totalCredit = 0m;
            var detailList = new List<LedgerMovementDetail>(acc.Movements.Count);
            foreach (var mv in acc.Movements)
            {
                totalDebit += mv.Debit;
                totalCredit += mv.Credit;
                running = Round(running + mv.Debit - mv.Credit);
                detailList.Add(new LedgerMovementDetail
                {
                    Date = mv.Date,
                    VoucherType = mv.VoucherType,
                    VoucherNumber = mv.VoucherNumber,
                    ReferenceNumber = mv.ReferenceNumber,
                    Particulars = mv.Particulars,
                    Narration = mv.Narration,
                    Source = mv.SourceKey,
                    Debit = mv.Debit,
                    Credit = mv.Credit,
                    RunningBalance = running
                });
            }

            var closing = Round(acc.OpeningBalance + totalDebit - totalCredit);
            snapshots.Add(new LedgerTotalSnapshot
            {
                ClientId = clientId,
                FinancialYear = financialYear,
                LedgerName = acc.Name,
                ParentGroup = acc.ParentGroup,
                OpeningBalance = Round(acc.OpeningBalance),
                TotalDebit = Round(totalDebit),
                TotalCredit = Round(totalCredit),
                ClosingBalance = closing,
                AsOnDate = toDate,
                DebitToDate = Round(totalDebit),
                CreditToDate = Round(totalCredit),
                BalanceAsOnDate = closing,
                MovementCount = acc.Movements.Count,
                MovementCountToDate = acc.Movements.Count
            });
            movementsByName[acc.Name] = detailList;
        }

        return new TallyAuthorityLedgerBook(
            clientId,
            financialYear,
            companyName ?? string.Empty,
            parsedVoucherCount,
            snapshots,
            movementsByName);
    }

    private static string CanonicalLedgerName(
        Dictionary<string, Accumulator> ledgers,
        Dictionary<string, string> identityIndex,
        string rawName)
    {
        var trimmed = rawName.Trim();
        if (ledgers.TryGetValue(trimmed, out var existing)) return existing.Name;
        var id = TallyMasterIdentity.Key(trimmed);
        return id.Length > 0 && identityIndex.TryGetValue(id, out var canonical) ? canonical : trimmed;
    }

    private static string StripInvalidXmlChars(string xml)
    {
        var sb = new StringBuilder(xml.Length);
        for (var i = 0; i < xml.Length; i++)
        {
            var ch = xml[i];
            if (ch == '&' && i + 2 < xml.Length && xml[i + 1] == '#')
            {
                var semi = xml.IndexOf(';', i + 2);
                if (semi > i + 2 && semi - i <= 8)
                {
                    var codeStr = xml.Substring(i + 2, semi - i - 2);
                    var parsed = codeStr.StartsWith("x", StringComparison.OrdinalIgnoreCase)
                        ? int.TryParse(codeStr[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hex) ? hex : -1
                        : int.TryParse(codeStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var dec) ? dec : -1;
                    if (parsed >= 0 && !IsValidXmlCodePoint(parsed))
                    {
                        i = semi;
                        continue;
                    }
                }
            }
            if (IsValidXmlCodePoint(ch))
                sb.Append(ch);
        }
        return sb.ToString();
    }

    private static bool IsValidXmlCodePoint(int ch) =>
        ch == 0x9 || ch == 0xA || ch == 0xD || (ch >= 0x20 && ch <= 0xD7FF) || (ch >= 0xE000 && ch <= 0xFFFD);

    private static string ElementText(XElement parent, string name) =>
        parent.Element(name)?.Value?.Trim() ?? string.Empty;

    private static bool IsYes(string value) =>
        value.Equals("Yes", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("True", StringComparison.OrdinalIgnoreCase) ||
        value.Equals("1", StringComparison.OrdinalIgnoreCase);

    private static string FirstNonEmpty(string a, string b) =>
        !string.IsNullOrWhiteSpace(a) ? a.Trim() : (b ?? string.Empty).Trim();

    private static bool TryParseDecimal(string raw, out decimal value)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            value = 0m;
            return false;
        }
        var cleaned = raw.Replace(",", string.Empty, StringComparison.Ordinal).Trim();
        return decimal.TryParse(cleaned, NumberStyles.Number | NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out value);
    }

    private static DateTime? ParseTallyDate(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (trimmed.Length == 8 &&
            DateTime.TryParseExact(trimmed, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var exact))
            return exact.Date;
        if (DateTime.TryParse(trimmed, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed))
            return parsed.Date;
        return null;
    }

    private static (DateTime FromDate, DateTime ToDate) FinancialYearRange(string financialYear)
    {
        var first = (financialYear ?? string.Empty)
            .Split('-', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault();
        if (!int.TryParse(first, out var year) || year < 1900 || year > 9998)
        {
            var today = DateTime.Today;
            year = today.Month >= 4 ? today.Year : today.Year - 1;
        }
        return (new DateTime(year, 4, 1), new DateTime(year + 1, 3, 31));
    }

    private static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    private sealed class Accumulator(string name, string parentGroup, decimal openingBalance)
    {
        public string Name { get; } = name;
        public string ParentGroup { get; } = parentGroup;
        public decimal OpeningBalance { get; } = openingBalance;
        public List<RawMovement> Movements { get; } = [];
    }

    private sealed record RawMovement(
        DateTime Date,
        decimal Debit,
        decimal Credit,
        string SourceKey,
        string VoucherType,
        string VoucherNumber,
        string ReferenceNumber,
        string Particulars,
        string Narration);
}
