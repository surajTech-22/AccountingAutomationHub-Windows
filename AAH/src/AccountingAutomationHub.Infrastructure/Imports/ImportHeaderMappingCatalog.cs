using System.Text.RegularExpressions;
using AccountingAutomationHub.Infrastructure.Sales;
using AccountingAutomationHub.Infrastructure.Tally;

namespace AccountingAutomationHub.Infrastructure.Imports;

public sealed record ImportHeaderFieldDefinition(
    string Module,
    string Key,
    string DisplayName,
    string RequiredGroup = "",
    bool Required = false);

public static class ImportHeaderMappingCatalog
{
    public const string Banking = "Banking";
    public const string Sales = "Sales";
    public const string Purchase = "Purchase";
    public const string Journal = "Journal";
    public const string Cash = "Cash";
    public const string Suspense = "Suspense";

    private static readonly string[] ModuleNames = [Banking, Sales, Purchase, Journal, Cash];
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<ImportHeaderFieldDefinition>> Fields = BuildFields();
    private static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> BuiltInAliases = BuildAliases();

    public static IReadOnlyList<string> Modules => ModuleNames;

    public static IReadOnlyList<ImportHeaderFieldDefinition> GetFields(string module) =>
        Fields.TryGetValue(NormalizeModule(module), out var fields) ? fields : Array.Empty<ImportHeaderFieldDefinition>();

    public static ImportHeaderFieldDefinition? FindField(string module, string key) =>
        GetFields(module).FirstOrDefault(item => item.Key.Equals(key?.Trim(), StringComparison.OrdinalIgnoreCase));

    public static string ResolveBuiltIn(string module, string sourceHeader)
    {
        var normalizedModule = NormalizeModule(module);
        var normalizedHeader = NormalizeHeader(sourceHeader);
        if (normalizedHeader.Length == 0) return string.Empty;
        if (normalizedModule.Equals(Sales, StringComparison.OrdinalIgnoreCase))
        {
            var sales = SalesManualFieldCatalog.ResolveBuiltInOnly(sourceHeader);
            if (sales.Length > 0) return sales;
        }
        return BuiltInAliases.TryGetValue(normalizedModule, out var aliases) && aliases.TryGetValue(normalizedHeader, out var canonical)
            ? canonical
            : string.Empty;
    }

    public static bool RequiredFieldsSatisfied(string module, IEnumerable<string> mappedCanonicalFields)
    {
        var normalizedModule = NormalizeModule(module);
        var set = mappedCanonicalFields.Where(value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        return normalizedModule switch
        {
            Banking => set.Contains("Date") && set.Contains("Narration") &&
                       (set.Contains("Debit") || set.Contains("Credit") || set.Contains("Amount")),
            Sales => set.Contains("DocumentDate") && set.Contains("DocumentNumber") &&
                     (set.Contains("DocumentValue") || set.Contains("TaxableValue") || set.Contains("ItemAmount")),
            Purchase => (set.Contains("InvoiceDate") || set.Contains("NoteDate")) &&
                        (set.Contains("InvoiceNo") || set.Contains("NoteNo")) &&
                        (set.Contains("SupplierName") || set.Contains("GSTIN")) &&
                        (set.Contains("TaxableValue") || set.Contains("InvoiceValue") || set.Contains("ItemAmount") || set.Contains("NoteValue")),
            Journal => set.Contains("Date") && set.Contains("Ledger") &&
                       (set.Contains("Amount") || set.Contains("Debit") || set.Contains("Credit")),
            Cash => set.Contains("Date") && set.Contains("EntryLedger") &&
                    (set.Contains("Amount") || set.Contains("Debit") || set.Contains("Credit")),
            Suspense => set.Contains("TransactionId") && set.Contains("MappedLedger"),
            _ => false
        };
    }

    public static IReadOnlyList<string> GetMissingRequiredDescriptions(string module, IEnumerable<string> mappedCanonicalFields)
    {
        var set = mappedCanonicalFields.Where(value => !string.IsNullOrWhiteSpace(value))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var missing = new List<string>();
        switch (NormalizeModule(module))
        {
            case Banking:
                if (!set.Contains("Date")) missing.Add("Date");
                if (!set.Contains("Narration")) missing.Add("Narration");
                if (!set.Contains("Debit") && !set.Contains("Credit") && !set.Contains("Amount")) missing.Add("Debit/Credit or Amount");
                break;
            case Sales:
                if (!set.Contains("DocumentDate")) missing.Add("Invoice / Note Date");
                if (!set.Contains("DocumentNumber")) missing.Add("Invoice / Note Number");
                if (!set.Contains("DocumentValue") && !set.Contains("TaxableValue") && !set.Contains("ItemAmount")) missing.Add("Invoice/Taxable/Item Amount");
                break;
            case Purchase:
                if (!set.Contains("SupplierName") && !set.Contains("GSTIN")) missing.Add("Supplier Name or GSTIN");
                if (!set.Contains("InvoiceNo") && !set.Contains("NoteNo")) missing.Add("Invoice / Debit Note Number");
                if (!set.Contains("InvoiceDate") && !set.Contains("NoteDate")) missing.Add("Invoice / Debit Note Date");
                if (!set.Contains("TaxableValue") && !set.Contains("InvoiceValue") && !set.Contains("ItemAmount") && !set.Contains("NoteValue"))
                    missing.Add("Taxable / Invoice / Item / Note Value");
                break;
            case Journal:
                if (!set.Contains("Date")) missing.Add("Date");
                if (!set.Contains("Ledger")) missing.Add("Ledger");
                if (!set.Contains("Amount") && !set.Contains("Debit") && !set.Contains("Credit")) missing.Add("Amount or Debit/Credit");
                break;
            case Cash:
                if (!set.Contains("Date")) missing.Add("Date");
                if (!set.Contains("EntryLedger")) missing.Add("Entry Ledger");
                if (!set.Contains("Amount") && !set.Contains("Debit") && !set.Contains("Credit")) missing.Add("Amount or Debit/Credit");
                break;
            case Suspense:
                if (!set.Contains("TransactionId")) missing.Add("Transaction ID");
                if (!set.Contains("MappedLedger")) missing.Add("Mapped Ledger");
                break;
        }
        return missing;
    }

    public static IReadOnlyList<string> FindUnmappedImportantHeaders(
        string? module,
        IReadOnlyList<string>? headers,
        IReadOnlyDictionary<string, string>? mapping)
    {
        _ = NormalizeModule(module);
        if (headers is null || headers.Count == 0)
            return [];

        var unmapped = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawHeader in headers)
        {
            var header = rawHeader?.Trim() ?? string.Empty;
            if (header.Length == 0 || !seen.Add(header))
                continue;

            if (mapping is not null &&
                mapping.TryGetValue(header, out var target) &&
                !string.IsNullOrWhiteSpace(target))
            {
                continue;
            }

            if (IsImportantGstOrDocumentHeader(header))
                unmapped.Add(header);
        }

        return unmapped;
    }

    private static bool IsImportantGstOrDocumentHeader(string header)
    {
        var compact = new string(header.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
        if (compact.Length == 0)
            return false;

        if (compact.Contains("integratedtax", StringComparison.Ordinal) ||
            compact.Contains("centraltax", StringComparison.Ordinal) ||
            compact.Contains("stateuttax", StringComparison.Ordinal) ||
            compact.Contains("statetax", StringComparison.Ordinal) ||
            compact.Contains("uttax", StringComparison.Ordinal) ||
            compact.Contains("placeofsupply", StringComparison.Ordinal) ||
            compact.Contains("taxablevalue", StringComparison.Ordinal) ||
            compact.Contains("taxableamt", StringComparison.Ordinal) ||
            compact.Contains("taxableamount", StringComparison.Ordinal) ||
            compact.Contains("assessablevalue", StringComparison.Ordinal) ||
            compact.Contains("gstin", StringComparison.Ordinal))
        {
            return true;
        }

        if (compact.Contains("cess", StringComparison.Ordinal) &&
            !compact.Contains("rate", StringComparison.Ordinal) &&
            !header.Contains('%', StringComparison.Ordinal))
        {
            return true;
        }

        var tokens = new string(header.Select(ch => char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : ' ').ToArray())
            .Split(' ', StringSplitOptions.RemoveEmptyEntries);

        if (tokens.Contains("pos", StringComparer.Ordinal))
            return true;

        var hasTaxToken = tokens.Any(token => token is "igst" or "cgst" or "sgst" or "utgst");
        if (hasTaxToken && !tokens.Any(token => token is "rate" or "percent" or "pct") && !header.Contains('%', StringComparison.Ordinal))
            return true;

        return false;
    }

    public static string NormalizeModule(string? module)
    {
        var value = (module ?? string.Empty).Trim();
        if (value.Equals("Bank", StringComparison.OrdinalIgnoreCase)) return Banking;
        if (value.Equals("Banking", StringComparison.OrdinalIgnoreCase)) return Banking;
        if (value.Equals("Sales", StringComparison.OrdinalIgnoreCase)) return Sales;
        if (value.Equals("Purchase", StringComparison.OrdinalIgnoreCase) || value.Equals("Purchases", StringComparison.OrdinalIgnoreCase)) return Purchase;
        if (value.Equals("Journal", StringComparison.OrdinalIgnoreCase) || value.Equals("Journals", StringComparison.OrdinalIgnoreCase)) return Journal;
        if (value.Equals("Cash", StringComparison.OrdinalIgnoreCase)) return Cash;
        if (value.Contains("Suspense", StringComparison.OrdinalIgnoreCase)) return Suspense;
        return value;
    }

    public static string NormalizeHeader(string? value) =>
        string.Concat((value ?? string.Empty).ToUpperInvariant().Where(char.IsLetterOrDigit));

    public static string GetExcelColumnLabel(int column)
    {
        if (column <= 0) return string.Empty;
        var value = column;
        var result = string.Empty;
        while (value > 0)
        {
            value--;
            result = (char)('A' + value % 26) + result;
            value /= 26;
        }
        return result;
    }

    public static int ComputeHeaderLikelihood(IEnumerable<string> values)
    {
        var score = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in values.Take(80))
        {
            var value = (raw ?? string.Empty).Trim();
            if (value.Length == 0) continue;
            if (seen.Add(NormalizeHeader(value))) score += 2;
            if (value.Any(char.IsLetter)) score += 3;
            if (value.Length is >= 2 and <= 60) score += 1;
            if (decimal.TryParse(value.Replace(",", string.Empty, StringComparison.Ordinal),
                    System.Globalization.NumberStyles.Any,
                    System.Globalization.CultureInfo.InvariantCulture, out _))
                score -= 3;
            if (DateTime.TryParse(value, out _)) score -= 2;
        }
        return score;
    }

    public static bool IsSummaryOrTotalRow(IReadOnlyDictionary<int, string>? cells)
    {
        if (cells is null || cells.Count == 0) return false;
        foreach (var raw in cells.OrderBy(pair => pair.Key).Take(8).Select(pair => pair.Value))
        {
            var text = (raw ?? string.Empty).Trim();
            if (text.Length == 0) continue;
            var upper = Regex.Replace(text.ToUpperInvariant(), @"\s+", " ").Trim();
            if (upper is "TOTAL" or "GRAND TOTAL" or "SUB TOTAL" or "SUBTOTAL" or "PAGE TOTAL" or
                "MONTH TOTAL" or "NET TOTAL" or "DAY TOTAL" or "VOUCHER TOTAL" or "TOTAL:" or "GRAND TOTAL:")
                return true;
            if (upper.StartsWith("TOTAL:", StringComparison.Ordinal) ||
                upper.StartsWith("SUB TOTAL", StringComparison.Ordinal) ||
                upper.StartsWith("SUBTOTAL", StringComparison.Ordinal) ||
                upper.StartsWith("GRAND TOTAL", StringComparison.Ordinal) ||
                upper.StartsWith("PAGE TOTAL", StringComparison.Ordinal) ||
                upper.StartsWith("MONTH TOTAL", StringComparison.Ordinal))
                return true;
            if (Regex.IsMatch(upper, @"^TOTAL\s*(?:\(|:|OF\b|FOR\b|\d|$)", RegexOptions.CultureInvariant))
                return true;
        }
        return false;
    }

    public static bool IsInterstatePlaceOfSupply(string? placeOfSupply, string? clientGstin)
    {
        var client = new string((clientGstin ?? string.Empty).Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());
        if (client.Length < 2 || !char.IsAsciiDigit(client[0]) || !char.IsAsciiDigit(client[1]))
            return false;
        var clientCode = client[..2];
        var pos = (placeOfSupply ?? string.Empty).Trim();
        if (pos.Length == 0) return false;

        var codeMatch = Regex.Match(pos, @"^\s*(?<code>\d{1,2})(?:\b|-)", RegexOptions.CultureInvariant);
        if (codeMatch.Success)
        {
            var posCode = codeMatch.Groups["code"].Value.PadLeft(2, '0');
            return !posCode.Equals(clientCode, StringComparison.OrdinalIgnoreCase);
        }

        try
        {
            var clientState = TallyConsolidatedStateNamePolicy.Normalize(clientCode);
            var posClean = Regex.Replace(pos, @"^\d+\s*[-–]\s*", string.Empty).Trim();
            return posClean.Length > 0 && !posClean.Equals(clientState, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static IReadOnlyDictionary<string, IReadOnlyList<ImportHeaderFieldDefinition>> BuildFields()
    {
        var result = new Dictionary<string, IReadOnlyList<ImportHeaderFieldDefinition>>(StringComparer.OrdinalIgnoreCase)
        {
            [Banking] =
            [
                new(Banking, "Date", "Transaction Date", "date", true),
                new(Banking, "ValueDate", "Value Date"),
                new(Banking, "Narration", "Narration / Particulars", "narration", true),
                new(Banking, "Debit", "Debit / Withdrawal", "money"),
                new(Banking, "Credit", "Credit / Deposit", "money"),
                new(Banking, "Amount", "Combined Amount", "money"),
                new(Banking, "Balance", "Running / Closing Balance"),
                new(Banking, "Reference", "Reference / Cheque / UTR"),
                new(Banking, "DrCr", "Dr / Cr Indicator")
            ],
            [Purchase] =
            [
                new(Purchase, "GSTIN", "Supplier GSTIN", "gstin", true),
                new(Purchase, "SupplierName", "Supplier Name"),
                new(Purchase, "SupplierPan", "Supplier PAN"),
                new(Purchase, "SupplierState", "Supplier State"),
                new(Purchase, "SupplierPincode", "Supplier Pincode"),
                new(Purchase, "SupplierAddressLine1", "Supplier Address Line 1"),
                new(Purchase, "SupplierAddressLine2", "Supplier Address Line 2"),
                new(Purchase, "SupplierAddressLine3", "Supplier Address Line 3"),
                new(Purchase, "InvoiceNo", "Invoice Number", "number", true),
                new(Purchase, "InvoiceDate", "Invoice Date", "date", true),
                new(Purchase, "InvoiceValue", "Invoice Value", "amount"),
                new(Purchase, "TaxableValue", "Taxable Value", "amount"),
                new(Purchase, "Rate", "GST Rate"),
                new(Purchase, "IGST", "IGST"), new(Purchase, "CGST", "CGST"), new(Purchase, "SGST", "SGST / UTGST"), new(Purchase, "Cess", "Cess"),
                new(Purchase, "PlaceOfSupply", "Place of Supply"), new(Purchase, "ReverseCharge", "Reverse Charge"),
                new(Purchase, "ITCAvailability", "ITC Availability"), new(Purchase, "GSTTreatment", "GST Treatment / GST Applicability"), new(Purchase, "Reason", "Reason / Remarks"),
                new(Purchase, "NoteNo", "Credit/Debit Note Number"), new(Purchase, "NoteDate", "Credit/Debit Note Date"),
                new(Purchase, "NoteValue", "Credit/Debit Note Value"),
                new(Purchase, "OriginalInvoiceNo", "Original Invoice Number"), new(Purchase, "OriginalInvoiceDate", "Original Invoice Date"),
                new(Purchase, "OriginalNoteNo", "Original Credit/Debit Note Number"), new(Purchase, "OriginalNoteDate", "Original Credit/Debit Note Date"),
                new(Purchase, "ReturnPeriod", "Return / GSTR Period"), new(Purchase, "FilingDate", "GSTR-1 Filing Date"),
                new(Purchase, "SupplyType", "Supply Type"), new(Purchase, "DocumentType", "Document Type"),
                new(Purchase, "ItemName", "Stock Item / Item Name"), new(Purchase, "HsnCode", "HSN Code"),
                new(Purchase, "ActualQuantity", "Actual Quantity / Qty"), new(Purchase, "Unit", "Unit / UOM"),
                new(Purchase, "ItemRate", "Item / Unit Rate"), new(Purchase, "BilledQuantity", "Billed Quantity"),
                new(Purchase, "ItemAmount", "Item Amount"), new(Purchase, "ItemPurchaseLedger", "Item Purchase Ledger"),
                new(Purchase, "Godown", "Godown / Location"), new(Purchase, "BatchName", "Batch Name"),
                new(Purchase, "DiscountPercent", "Discount %"), new(Purchase, "DiscountAmount", "Discount Amount"),
                new(Purchase, "OrderNumber", "Order Number"), new(Purchase, "TrackingNumber", "Tracking Number"),
                new(Purchase, "ManufacturingDate", "Manufacturing Date"), new(Purchase, "ExpiryDate", "Expiry Date"),
                new(Purchase, "ItemDescription", "Item Description"), new(Purchase, "CostCentre", "Cost Centre"),
                new(Purchase, "FreeQuantity", "Free Quantity"),
                new(Purchase, "RoundOff", "Round Off"), new(Purchase, "PurchaseLedger", "Purchase Ledger"),
                new(Purchase, "IgstLedger", "IGST Ledger"), new(Purchase, "CgstLedger", "CGST Ledger"),
                new(Purchase, "SgstLedger", "SGST Ledger"), new(Purchase, "Narration", "Narration / Remarks"),
                new(Purchase, "GstDate", "GST Date"), new(Purchase, "CessRate", "Cess Rate %"),
                new(Purchase, "Irn", "IRN"),
                new(Purchase, "IrnAcknowledgementNumber", "IRN Acknowledgement Number"),
                new(Purchase, "IrnAcknowledgementDate", "IRN Acknowledgement Date", "date")
            ],
            [Journal] =
            [
                new(Journal, "VoucherNo", "Voucher Number"), new(Journal, "Date", "Voucher Date", "date", true),
                new(Journal, "Ledger", "Ledger / Particulars", "ledger", true), new(Journal, "Amount", "Amount", "money"),
                new(Journal, "Debit", "Debit", "money"), new(Journal, "Credit", "Credit", "money"), new(Journal, "DrCr", "Dr / Cr"),
                new(Journal, "Narration", "Narration"), new(Journal, "TaxHead", "Tax Head"), new(Journal, "Role", "Line Role"), new(Journal, "VoucherType", "Voucher Type")
            ],
            [Cash] =
            [
                new(Cash, "Date", "Date", "date", true), new(Cash, "VoucherNo", "Voucher / Reference Number"),
                new(Cash, "EntryLedger", "Entry Ledger", "ledger", true), new(Cash, "CommonLedger", "Common / Cash Ledger"),
                new(Cash, "Amount", "Amount", "money"), new(Cash, "Debit", "Debit", "money"), new(Cash, "Credit", "Credit", "money"),
                new(Cash, "DrCr", "Dr / Cr"), new(Cash, "Narration", "Narration"), new(Cash, "Reference", "Reference")
            ],
            [Suspense] =
            [
                new(Suspense, "TransactionId", "Transaction ID", "id", true), new(Suspense, "Date", "Date"),
                new(Suspense, "Narration", "Narration"), new(Suspense, "Amount", "Amount"),
                new(Suspense, "MappedLedger", "Mapped Ledger", "ledger", true), new(Suspense, "MasterId", "MASTERID"),
                new(Suspense, "Remarks", "Remarks")
            ]
        };

        var salesFields = SalesManualFieldCatalog.TargetFields
            .Select(field => new ImportHeaderFieldDefinition(
                Sales,
                field,
                SalesManualFieldCatalog.DisplayName(field),
                field.Equals("DocumentDate", StringComparison.OrdinalIgnoreCase) ? "date" :
                field.Equals("DocumentNumber", StringComparison.OrdinalIgnoreCase) ? "number" :
                field is "DocumentValue" or "TaxableValue" or "ItemAmount" ? "amount" : string.Empty,
                field is "DocumentDate" or "DocumentNumber"))
            .ToArray();
        result[Sales] = salesFields;
        return result;
    }

    private static IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> BuildAliases()
    {
        var result = new Dictionary<string, IReadOnlyDictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> Map(params (string Canonical, string[] Aliases)[] entries)
        {
            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
                foreach (var alias in entry.Aliases.Append(entry.Canonical))
                {
                    var key = NormalizeHeader(alias);
                    if (key.Length > 0 && !map.ContainsKey(key)) map[key] = entry.Canonical;
                }
            return map;
        }

        result[Banking] = Map(
            ("Date", ["Date", "Transaction Date", "Txn Date", "Tran Date", "Post Date", "Booking Date", "Posting Date", "Post.Dt", "Post Dt", "Txn.Dt", "Txn Dt", "Tran.Dt", "Tran Dt"]),
            ("ValueDate", ["Value Date", "Val Date", "Val.Dt", "Val Dt"]),
            ("Narration", ["Narration", "Particulars", "Details", "Description", "Transaction Details", "Remarks", "Memo"]),
            ("Debit", ["Debit", "Debit Amount", "Amount Dr", "Amt Dr", "Withdrawal", "Withdrawals", "Paid Out", "Payment"]),
            ("Credit", ["Credit", "Credit Amount", "Amount Cr", "Amt Cr", "Deposit", "Deposits", "Received In", "Receipt"]),
            ("Amount", ["Amount", "Transaction Amount", "Txn Amt", "Net Amt", "Total Amt", "Figure"]),
            ("Balance", ["Balance", "Running Balance", "Closing Balance", "Available Balance"]),
            ("Reference", ["Reference", "Ref No", "Cheque No", "Chq No", "UTR", "Transaction ID", "Txn ID"]),
            ("DrCr", ["Dr/Cr", "Dr Cr", "Type", "Transaction Type"]));

        result[Purchase] = Map(
            ("GSTIN", ["GSTIN", "Supplier GSTIN", "GSTIN of Supplier", "Vendor GSTIN", "GSTIN/UIN", "Party GSTIN"]),
            ("SupplierName", ["Supplier Name", "Vendor Name", "Vendor", "Party Name", "Trade/Legal Name", "Trade Name"]),
            ("SupplierPan", ["Supplier PAN", "PAN", "PAN No", "PAN Number", "Income Tax Number", "Party PAN", "Vendor PAN"]),
            ("SupplierState", ["Supplier State", "State", "Party State", "State Name"]),
            ("SupplierPincode", ["Supplier Pincode", "Pincode", "PIN", "PIN Code", "Postal Code", "Zip Code"]),
            ("SupplierAddressLine1", ["Supplier Address", "Supplier Address 1", "Supplier Address Line 1", "Address", "Address 1", "Address Line 1", "Party Address"]),
            ("SupplierAddressLine2", ["Supplier Address 2", "Supplier Address Line 2", "Address 2", "Address Line 2"]),
            ("SupplierAddressLine3", ["Supplier Address 3", "Supplier Address Line 3", "Address 3", "Address Line 3"]),
            ("Irn", ["IRN", "E-Invoice IRN", "Invoice Reference Number"]),
            ("IrnAcknowledgementNumber", ["IRN Ack No", "IRN Acknowledgement No", "IRN Acknowledgement Number", "Ack No", "Ack Number", "Acknowledgement No", "Acknowledgement Number"]),
            ("IrnAcknowledgementDate", ["IRN Ack Date", "IRN Acknowledgement Date", "Ack Date", "Acknowledgement Date"]),
            ("InvoiceNo", ["Invoice No", "Invoice No.", "Invoice Number", "Document No", "Bill No", "Bill No.", "Vch No", "Voucher No"]),
            ("InvoiceDate", ["Invoice Date", "Document Date", "Bill Date", "Date", "Voucher Date"]),
            ("InvoiceValue", ["Invoice Value", "Invoice Total", "Document Value", "Net Amount", "Grand Total", "Bill Total"]),
            ("TaxableValue", ["Taxable Value", "Taxable Amount", "Taxable Amt"]),
            ("Rate", ["Rate", "GST Rate", "Rate %", "Tax Rate", "Tax Rate(%)", "Tax Rate %"]),
            ("IGST", ["IGST", "Integrated Tax", "IGST Amount"]),
            ("CGST", ["CGST", "Central Tax", "CGST Amount"]),
            ("SGST", ["SGST", "State Tax", "State/UT Tax", "UTGST", "SGST Amount"]),
            ("Cess", ["Cess", "Cess Amount"]),
            ("CessRate", ["Cess Rate", "Cess %", "Cess Rate %"]),
            ("RoundOff", ["Round Off", "Roundoff", "Rounding"]),
            ("PurchaseLedger", ["Purchase Ledger", "Purchase Account"]),
            ("IgstLedger", ["IGST Ledger", "Input IGST Ledger"]),
            ("CgstLedger", ["CGST Ledger", "Input CGST Ledger"]),
            ("SgstLedger", ["SGST Ledger", "Input SGST Ledger"]),
            ("GstDate", ["GST Date"]),
            ("Narration", ["Narration", "Remarks"]),
            ("PlaceOfSupply", ["Place of Supply", "State of Supply", "Supply State", "POS"]), ("ReverseCharge", ["Reverse Charge", "RCM"]),
            ("ITCAvailability", ["ITC Availability", "ITC Available"]), ("GSTTreatment", ["GST Treatment", "GST Applicability", "Tax Treatment", "ITC Treatment", "2B Treatment"]), ("Reason", ["Reason"]),
            ("NoteNo", ["CR/DR Note No", "Credit Note No", "Debit Note No"]), ("NoteDate", ["CR/DR Note Date", "Credit Note Date", "Debit Note Date"]),
            ("NoteValue", ["CR/DR Note Value", "Credit Note Value", "Debit Note Value"]),
            ("OriginalInvoiceNo", ["Original Invoice No", "Original Invoice Number"]), ("OriginalInvoiceDate", ["Original Invoice Date"]),
            ("OriginalNoteNo", ["Original CR/DR Note No", "Original Credit Note No", "Original Debit Note No"]), ("OriginalNoteDate", ["Original CR/DR Note Date", "Original Credit Note Date", "Original Debit Note Date"]),
            ("ReturnPeriod", ["Return Period", "GSTR2A Period", "GSTR2B Period", "Return Tax Period"]), ("FilingDate", ["Filing Date", "GSTR1 Filing Date", "Date of Filing"]),
            ("SupplyType", ["Supply Type", "Place Supply Type"]), ("DocumentType", ["Document Type", "Doc Type"]),
            ("ItemName", ["Item Name", "Stock Item", "Stock Item Name", "Product"]),
            ("HsnCode", ["HSN", "HSN Code", "HSN/SAC"]),
            ("ActualQuantity", ["Quantity", "Qty", "Actual Qty", "Actual Quantity", "Bags"]),
            ("Unit", ["Unit", "Units", "UOM", "UQC"]),
            ("ItemRate", ["Item Rate", "Unit Rate", "Price", "Rate Per Unit"]),
            ("BilledQuantity", ["Billed Qty", "Billed Quantity"]),
            ("ItemAmount", ["Item Amount", "Line Amount"]),
            ("ItemPurchaseLedger", ["Item Purchase Ledger"]),
            ("Godown", ["Godown", "Location", "Warehouse"]), ("BatchName", ["Batch", "Batch Name"]),
            ("DiscountPercent", ["Discount %", "Discount Percent"]), ("DiscountAmount", ["Discount Amount"]),
            ("OrderNumber", ["Order No", "Order Number", "PO No", "PO Number"]), ("TrackingNumber", ["Tracking No", "Tracking Number"]),
            ("ManufacturingDate", ["Manufacturing Date", "Mfg Date"]), ("ExpiryDate", ["Expiry Date", "Exp Date"]),
            ("ItemDescription", ["Item Description", "Description"]), ("CostCentre", ["Cost Centre", "Cost Center"]),
            ("FreeQuantity", ["Free Qty", "Free Quantity"]));

        result[Journal] = Map(
            ("VoucherNo", ["Voucher No", "Voucher Number", "Vch No", "Voucher"]), ("Date", ["Date", "Voucher Date"]),
            ("Ledger", ["Ledger", "Ledger Name", "Particulars", "Account"]), ("Amount", ["Amount", "Amount INR", "Value"]),
            ("Debit", ["Debit", "Debit Amount", "Dr", "Dr Amount"]), ("Credit", ["Credit", "Credit Amount", "Cr", "Cr Amount"]),
            ("DrCr", ["Dr/Cr", "Debit/Credit", "Type"]), ("Narration", ["Narration", "Description", "Remarks"]),
            ("TaxHead", ["Tax Head", "GST Head", "Tax Type"]), ("Role", ["Role", "Line Role", "Journal Role"]), ("VoucherType", ["Voucher Type", "Vch Type"]));

        result[Cash] = Map(
            ("Date", ["Date", "Voucher Date", "Cash Date"]), ("VoucherNo", ["Voucher No", "Reference No", "Ref No"]),
            ("EntryLedger", ["Entry Ledger", "Ledger", "Ledger Name", "Particulars"]), ("CommonLedger", ["Common Ledger", "Cash Ledger", "Cash-in-Hand", "Cash In Hand"]),
            ("Amount", ["Amount", "Value"]), ("Debit", ["Debit", "Dr", "Debit Amount"]), ("Credit", ["Credit", "Cr", "Credit Amount"]),
            ("DrCr", ["Dr/Cr", "Type"]), ("Narration", ["Narration", "Description", "Remarks"]), ("Reference", ["Reference", "Reference No", "Ref No"]));

        result[Suspense] = Map(
            ("TransactionId", ["Transaction ID", "TransactionId", "ID"]), ("Date", ["Date"]), ("Narration", ["Narration", "Description", "Particulars"]),
            ("Amount", ["Amount"]), ("MappedLedger", ["Mapped Ledger", "Ledger", "Ledger Name"]), ("MasterId", ["MASTERID", "Master ID"]), ("Remarks", ["Remarks", "Reason"]));
        return result;
    }
}
