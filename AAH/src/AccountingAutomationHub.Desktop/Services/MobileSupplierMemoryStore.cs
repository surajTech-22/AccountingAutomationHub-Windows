using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using AccountingAutomationHub.Domain.Common;
using AccountingAutomationHub.Domain.Masters;
using AccountingAutomationHub.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;

namespace AccountingAutomationHub.Desktop.Services;

/// <summary>
/// Shared offline self-learning SQLite supplier memory for Mobile Link &amp; InvoiceVisionChild v2.
/// Learns in 1 shot from every user confirmation or explicit "Teach AI" action:
/// canonical supplier name, OCR aliases, preferred direction/mode, HSN-&gt;GST rate map, and few-shot JSON.
/// </summary>
internal static class MobileSupplierMemoryStore
{
    private static readonly decimal[] SupportedGstRates = [0m, 0.1m, 0.25m, 1m, 1.5m, 3m, 5m, 6m, 7.5m, 12m, 18m, 28m, 40m];
    private static readonly object Gate = new();

    public static string DatabasePath => Path.Combine(ApplicationDataPaths.RootFolder, "MobileLink", "supplier_memory.db");

    public sealed record PendingLearnedLabelEntry(
        string AgentName,
        string FieldRole,
        string LabelText,
        string LabelNorm,
        string UserHint,
        string DiscountMode);

    public sealed record SupplierMemoryInfo(
        bool Found,
        string Gstin,
        string CanonicalName,
        int ConfirmedCount,
        int HsnRateCount,
        string PreferredDirection,
        string PreferredRecognitionMode,
        string LastConfirmedUtc);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> InitializedDbPaths =
        new(StringComparer.OrdinalIgnoreCase);

    private static SqliteConnection OpenConnection()
    {
        var dbPath = DatabasePath;
        Directory.CreateDirectory(Path.GetDirectoryName(dbPath)!);
        var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False;");
        conn.Open();
        using var pragma = conn.CreateCommand();
        pragma.CommandText = "PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;";
        pragma.ExecuteNonQuery();
        if (InitializedDbPaths.TryAdd(dbPath, 0))
            EnsureSchema(conn);
        return conn;
    }

    private static void EnsureSchema(SqliteConnection conn)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS supplier_profiles (
                gstin TEXT PRIMARY KEY,
                canonical_name TEXT NOT NULL DEFAULT '',
                aliases_json TEXT NOT NULL DEFAULT '[]',
                preferred_direction TEXT NOT NULL DEFAULT '',
                preferred_recognition_mode TEXT NOT NULL DEFAULT '',
                tax_inclusive_hint INTEGER NOT NULL DEFAULT 0,
                confirmed_count INTEGER NOT NULL DEFAULT 0,
                last_confirmed_utc TEXT NOT NULL DEFAULT '',
                best_example_json TEXT NOT NULL DEFAULT '{}',
                seller_address TEXT NOT NULL DEFAULT '',
                seller_pan TEXT NOT NULL DEFAULT '',
                tax_basis TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS supplier_hsn_rates (
                gstin TEXT NOT NULL,
                hsn_code TEXT NOT NULL,
                gst_rate REAL NOT NULL,
                sample_description TEXT NOT NULL DEFAULT '',
                hit_count INTEGER NOT NULL DEFAULT 1,
                updated_utc TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (gstin, hsn_code)
            );
            CREATE TABLE IF NOT EXISTS supplier_corrections (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                gstin TEXT NOT NULL,
                invoice_number TEXT NOT NULL DEFAULT '',
                field_diffs_json TEXT NOT NULL DEFAULT '{}',
                learned_utc TEXT NOT NULL DEFAULT ''
            );
            CREATE TABLE IF NOT EXISTS supplier_layout_rules (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                supplier_gstin TEXT NOT NULL DEFAULT '',
                supplier_name_norm TEXT NOT NULL DEFAULT '',
                layout_hash TEXT NOT NULL DEFAULT '',
                header_signature TEXT NOT NULL DEFAULT '',
                rule_json TEXT NOT NULL,
                source TEXT NOT NULL DEFAULT 'user_confirmed',
                confidence REAL NOT NULL DEFAULT 0.85,
                hit_count INTEGER NOT NULL DEFAULT 1,
                success_count INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                UNIQUE(supplier_gstin, layout_hash)
            );
            CREATE TABLE IF NOT EXISTS learned_region_labels (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                scope TEXT NOT NULL DEFAULT 'global',
                supplier_gstin TEXT NOT NULL DEFAULT '',
                agent_name TEXT NOT NULL,
                field_role TEXT NOT NULL DEFAULT '',
                label_text TEXT NOT NULL,
                label_norm TEXT NOT NULL,
                user_hint TEXT NOT NULL DEFAULT '',
                discount_mode TEXT NOT NULL DEFAULT '',
                hit_count INTEGER NOT NULL DEFAULT 1,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                UNIQUE(scope, supplier_gstin, agent_name, field_role, label_norm)
            );
            CREATE INDEX IF NOT EXISTS idx_learned_region_labels_lookup
                ON learned_region_labels(scope, supplier_gstin, agent_name);
            CREATE TABLE IF NOT EXISTS party_name_aliases (
                client_id INTEGER NOT NULL DEFAULT 0,
                financial_year TEXT NOT NULL DEFAULT '',
                module TEXT NOT NULL DEFAULT 'Purchase' COLLATE NOCASE,
                source_key TEXT NOT NULL DEFAULT '' COLLATE NOCASE,
                source_name TEXT NOT NULL DEFAULT '',
                source_gstin TEXT NOT NULL DEFAULT '' COLLATE NOCASE,
                target_ledger_name TEXT NOT NULL,
                updated_utc TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (client_id, financial_year, module, source_key, source_gstin)
            );
            CREATE TABLE IF NOT EXISTS supplier_field_rules (
                supplier_gstin TEXT NOT NULL,
                field_key TEXT NOT NULL,
                format_mask TEXT NOT NULL DEFAULT '',
                format_regex TEXT NOT NULL DEFAULT '',
                date_format TEXT NOT NULL DEFAULT '',
                presentation_style TEXT NOT NULL DEFAULT '',
                expected_presence TEXT NOT NULL DEFAULT 'optional',
                preferred_value TEXT NOT NULL DEFAULT '',
                sample_value TEXT NOT NULL DEFAULT '',
                anchor_label TEXT NOT NULL DEFAULT '',
                min_len INTEGER NOT NULL DEFAULT 0,
                max_len INTEGER NOT NULL DEFAULT 0,
                hit_count INTEGER NOT NULL DEFAULT 1,
                updated_utc TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (supplier_gstin, field_key)
            );
            CREATE TABLE IF NOT EXISTS supplier_table_blueprints (
                supplier_gstin TEXT NOT NULL,
                table_role TEXT NOT NULL,
                header_signature TEXT NOT NULL,
                col_count INTEGER NOT NULL DEFAULT 0,
                headers_json TEXT NOT NULL DEFAULT '[]',
                col_map_json TEXT NOT NULL DEFAULT '{}',
                tax_layout TEXT NOT NULL DEFAULT '',
                discount_cols_json TEXT NOT NULL DEFAULT '[]',
                tax_basis TEXT NOT NULL DEFAULT '',
                required_on_invoice INTEGER NOT NULL DEFAULT 0,
                has_total_footer INTEGER NOT NULL DEFAULT 0,
                min_rows_seen INTEGER NOT NULL DEFAULT 1,
                hit_count INTEGER NOT NULL DEFAULT 1,
                updated_utc TEXT NOT NULL DEFAULT '',
                PRIMARY KEY (supplier_gstin, table_role, header_signature)
            );
            CREATE TABLE IF NOT EXISTS supplier_logos (
                supplier_gstin TEXT PRIMARY KEY,
                canonical_name TEXT NOT NULL DEFAULT '',
                logo_dhash TEXT NOT NULL DEFAULT '',
                hsv_hist_json TEXT NOT NULL DEFAULT '',
                orb_desc_b64 TEXT NOT NULL DEFAULT '',
                orb_cols INTEGER NOT NULL DEFAULT 32,
                bbox_norm_json TEXT NOT NULL DEFAULT '[]',
                logo_png_blob BLOB,
                hit_count INTEGER NOT NULL DEFAULT 1,
                updated_utc TEXT NOT NULL DEFAULT ''
            );
            """;
        cmd.ExecuteNonQuery();
        foreach (var colSql in new[]
        {
            "ALTER TABLE supplier_profiles ADD COLUMN seller_address TEXT NOT NULL DEFAULT ''",
            "ALTER TABLE supplier_profiles ADD COLUMN seller_pan TEXT NOT NULL DEFAULT ''",
            "ALTER TABLE supplier_profiles ADD COLUMN tax_basis TEXT NOT NULL DEFAULT ''"
        })
        {
            try
            {
                using var alter = conn.CreateCommand();
                alter.CommandText = colSql;
                alter.ExecuteNonQuery();
            }
            catch { }
        }
    }

    public static SupplierMemoryInfo GetSupplierSummary(string? gstin)
    {
        var norm = MobileInvoicePartyIdentityResolver.NormalizeGstin(gstin ?? string.Empty);
        if (!MobileInvoicePartyIdentityResolver.ValidGstin(norm) || !File.Exists(DatabasePath))
            return new SupplierMemoryInfo(false, norm, string.Empty, 0, 0, string.Empty, string.Empty, string.Empty);

        try
        {
            lock (Gate)
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT p.canonical_name, p.preferred_direction, p.preferred_recognition_mode,
                           p.confirmed_count, p.last_confirmed_utc,
                           (SELECT COUNT(*) FROM supplier_hsn_rates h WHERE h.gstin = p.gstin) AS hsn_cnt
                    FROM supplier_profiles p
                    WHERE p.gstin = $g;
                    """;
                cmd.Parameters.AddWithValue("$g", norm);
                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                    return new SupplierMemoryInfo(false, norm, string.Empty, 0, 0, string.Empty, string.Empty, string.Empty);

                return new SupplierMemoryInfo(
                    true,
                    norm,
                    reader.IsDBNull(0) ? string.Empty : reader.GetString(0),
                    reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                    reader.IsDBNull(5) ? 0 : reader.GetInt32(5),
                    reader.IsDBNull(1) ? string.Empty : reader.GetString(1),
                    reader.IsDBNull(2) ? string.Empty : reader.GetString(2),
                    reader.IsDBNull(4) ? string.Empty : reader.GetString(4));
            }
        }
        catch
        {
            return new SupplierMemoryInfo(false, norm, string.Empty, 0, 0, string.Empty, string.Empty, string.Empty);
        }
    }

    public static string RecordConfirmedInvoice(MobileInvoiceQueueItem scan, MobileInvoiceMappedResult mapped, string? clientGstin = null)
    {
        var pendingLabels = ExtractPendingLearnedLabels(scan?.PayloadJson);
        var gstin = MobileInvoicePartyIdentityResolver.NormalizeGstin(mapped.CounterpartyGstin);
        var normClient = MobileInvoicePartyIdentityResolver.NormalizeGstin(clientGstin ?? string.Empty);
        if (!string.IsNullOrEmpty(normClient) && gstin.Equals(normClient, StringComparison.OrdinalIgnoreCase))
            return "Supplier memory skipped: counterparty GSTIN matches client's own GSTIN.";
        if (!MobileInvoicePartyIdentityResolver.ValidGstin(gstin))
        {
            if (pendingLabels.Count > 0)
            {
                var nowGlobal = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
                lock (Gate)
                {
                    using var gConn = OpenConnection();
                    using var gTx = gConn.BeginTransaction();
                    var savedGlobal = UpsertLearnedRegionLabels(gConn, gTx, pendingLabels, string.Empty, nowGlobal);
                    gTx.Commit();
                    if (savedGlobal > 0)
                        return $"Supplier memory skipped (invalid GSTIN); committed {savedGlobal} global learned label(s).";
                }
            }
            return "Supplier memory skipped: counterparty GSTIN is missing or invalid.";
        }

        var canonicalName = (mapped.CounterpartyName ?? string.Empty).Trim();
        var originalOcrName = ExtractOriginalPartyName(scan?.PayloadJson ?? string.Empty, mapped.Direction);
        var mode = mapped.IsInventoryInvoiceMode ? "Item Invoice" : "Accounting Invoice";
        var nowUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);

        lock (Gate)
        {
            using var conn = OpenConnection();
            using var tx = conn.BeginTransaction();

            var aliases = new List<string>();
            var prevCount = 0;
            var prevTaxInclusive = 0;
            using (var sel = conn.CreateCommand())
            {
                sel.Transaction = tx;
                sel.CommandText = "SELECT canonical_name, aliases_json, tax_inclusive_hint, confirmed_count FROM supplier_profiles WHERE gstin = $g;";
                sel.Parameters.AddWithValue("$g", gstin);
                using var r = sel.ExecuteReader();
                if (r.Read())
                {
                    if (string.IsNullOrWhiteSpace(canonicalName) && !r.IsDBNull(0))
                        canonicalName = r.GetString(0).Trim();
                    prevTaxInclusive = r.IsDBNull(2) ? 0 : r.GetInt32(2);
                    prevCount = r.IsDBNull(3) ? 0 : r.GetInt32(3);
                    if (!r.IsDBNull(1))
                    {
                        try
                        {
                            var arr = JsonSerializer.Deserialize<List<string>>(r.GetString(1));
                            if (arr is not null) aliases.AddRange(arr.Where(x => !string.IsNullOrWhiteSpace(x)));
                        }
                        catch { }
                    }
                }
            }

            foreach (var cand in new[] { originalOcrName, canonicalName })
            {
                if (!string.IsNullOrWhiteSpace(cand) && !aliases.Any(a => a.Equals(cand, StringComparison.OrdinalIgnoreCase)))
                    aliases.Add(cand.Trim());
            }
            if (aliases.Count > 20)
                aliases = aliases.Skip(aliases.Count - 20).ToList();

            var payloadTaxBasis = string.Empty;
            try
            {
                if (scan?.PayloadJson is { } rawPayloadJson &&
                    !string.IsNullOrWhiteSpace(rawPayloadJson) &&
                    JsonNode.Parse(rawPayloadJson) is JsonObject pObj)
                {
                    payloadTaxBasis = (pObj["taxBasis"]?.ToString()
                        ?? (pObj["canonical"] as JsonObject)?["taxBasis"]?.ToString()
                        ?? string.Empty).Trim();
                }
            }
            catch { }

            var taxSum = mapped.CgstTotal + mapped.SgstTotal + mapped.IgstTotal;
            var hasExplicitExclusive = taxSum > 0m && mapped.Lines.Any(l =>
                l.Rate > 0m && l.Quantity > 0m &&
                (Math.Abs(l.Rate * l.Quantity - l.Taxable) <= 1.00m ||
                 (l.Discount > 0m && Math.Abs(l.Rate * l.Quantity - l.Discount - l.Taxable) <= 1.00m)) &&
                l.LineTotal > l.Taxable + 0.50m);
            var hasExplicitInclusive = !hasExplicitExclusive && taxSum > 0m && mapped.Lines.Any(l =>
                l.Rate > 0m && l.Quantity > 0m && l.Discount <= 0.01m &&
                Math.Abs(l.Rate * l.Quantity - l.LineTotal) <= 1.00m &&
                Math.Abs(l.Rate * l.Quantity - l.Taxable) > 1.00m);

            int inferredInclusive;
            bool taxBasisConfirmed;
            if (payloadTaxBasis.Equals("Exclusive", StringComparison.OrdinalIgnoreCase))
            {
                inferredInclusive = 0;
                taxBasisConfirmed = true;
            }
            else if (payloadTaxBasis.Equals("Inclusive", StringComparison.OrdinalIgnoreCase))
            {
                inferredInclusive = 1;
                taxBasisConfirmed = true;
            }
            else if (hasExplicitExclusive)
            {
                inferredInclusive = 0;
                taxBasisConfirmed = true;
            }
            else if (hasExplicitInclusive)
            {
                inferredInclusive = 1;
                taxBasisConfirmed = true;
            }
            else
            {
                inferredInclusive = 0;
                taxBasisConfirmed = false;
            }

            var sellerAddress = (mapped.CounterpartyAddress ?? string.Empty).Trim();
            var sellerPin = new string((mapped.CounterpartyPincode ?? string.Empty).Where(char.IsDigit).ToArray());
            if (sellerPin.Length == 6 && !sellerAddress.Contains(sellerPin, StringComparison.Ordinal))
                sellerAddress = sellerAddress.Length > 0 ? $"{sellerAddress}, {sellerPin}" : sellerPin;
            var sellerPan = (mapped.CounterpartyPan ?? string.Empty).Trim().ToUpperInvariant();
            if (sellerPan.Length != 10 && gstin.Length == 15)
                sellerPan = gstin.Substring(2, 10);

            var compactExample = BuildCompactExampleJson(mapped);
            using (var upsert = conn.CreateCommand())
            {
                upsert.Transaction = tx;
                upsert.CommandText = """
                    INSERT INTO supplier_profiles(
                        gstin, canonical_name, aliases_json, preferred_direction,
                        preferred_recognition_mode, tax_inclusive_hint, confirmed_count,
                        last_confirmed_utc, best_example_json, seller_address, seller_pan, tax_basis
                    ) VALUES ($g, $name, $aliases, $dir, $mode, $incl, $cnt, $utc, $ex, $addr, $pan, $basis)
                    ON CONFLICT(gstin) DO UPDATE SET
                        canonical_name = excluded.canonical_name,
                        aliases_json = excluded.aliases_json,
                        preferred_direction = excluded.preferred_direction,
                        preferred_recognition_mode = excluded.preferred_recognition_mode,
                        tax_inclusive_hint = excluded.tax_inclusive_hint,
                        confirmed_count = excluded.confirmed_count,
                        last_confirmed_utc = excluded.last_confirmed_utc,
                        best_example_json = excluded.best_example_json,
                        seller_address = CASE WHEN excluded.seller_address <> '' THEN excluded.seller_address ELSE supplier_profiles.seller_address END,
                        seller_pan = CASE WHEN excluded.seller_pan <> '' THEN excluded.seller_pan ELSE supplier_profiles.seller_pan END,
                        tax_basis = CASE WHEN excluded.tax_basis <> '' THEN excluded.tax_basis ELSE supplier_profiles.tax_basis END;
                    """;
                upsert.Parameters.AddWithValue("$g", gstin);
                upsert.Parameters.AddWithValue("$name", canonicalName);
                upsert.Parameters.AddWithValue("$aliases", JsonSerializer.Serialize(aliases));
                upsert.Parameters.AddWithValue("$dir", (mapped.Direction ?? string.Empty).Trim());
                upsert.Parameters.AddWithValue("$mode", mode);
                upsert.Parameters.AddWithValue("$incl", taxBasisConfirmed ? inferredInclusive : prevTaxInclusive);
                upsert.Parameters.AddWithValue("$cnt", prevCount + 1);
                upsert.Parameters.AddWithValue("$utc", nowUtc);
                upsert.Parameters.AddWithValue("$ex", compactExample);
                upsert.Parameters.AddWithValue("$addr", sellerAddress);
                upsert.Parameters.AddWithValue("$pan", sellerPan);
                upsert.Parameters.AddWithValue("$basis", taxBasisConfirmed ? (inferredInclusive != 0 ? "Inclusive" : "Exclusive") : (prevCount > 0 ? string.Empty : "Exclusive"));
                upsert.ExecuteNonQuery();
            }

            var learnedHsn = 0;
            foreach (var line in mapped.Lines)
            {
                var hsn = new string((line.HsnSac ?? string.Empty).Where(char.IsDigit).ToArray());
                if (hsn.Length < 4) continue;
                if (hsn.Length > 8) hsn = hsn[..8];
                if (!SupportedGstRates.Any(rate => Math.Abs(rate - line.GstRate) <= 0.01m)) continue;

                using var hsnCmd = conn.CreateCommand();
                hsnCmd.Transaction = tx;
                hsnCmd.CommandText = """
                    INSERT INTO supplier_hsn_rates(gstin, hsn_code, gst_rate, sample_description, hit_count, updated_utc)
                    VALUES ($g, $hsn, $rate, $desc, 1, $utc)
                    ON CONFLICT(gstin, hsn_code) DO UPDATE SET
                        gst_rate = excluded.gst_rate,
                        sample_description = CASE WHEN excluded.sample_description <> '' THEN excluded.sample_description ELSE supplier_hsn_rates.sample_description END,
                        hit_count = supplier_hsn_rates.hit_count + 1,
                        updated_utc = excluded.updated_utc;
                    """;
                hsnCmd.Parameters.AddWithValue("$g", gstin);
                hsnCmd.Parameters.AddWithValue("$hsn", hsn);
                hsnCmd.Parameters.AddWithValue("$rate", (double)line.GstRate);
                var desc = (line.Description ?? string.Empty).Trim();
                hsnCmd.Parameters.AddWithValue("$desc", desc.Length > 80 ? desc[..80] : desc);
                hsnCmd.Parameters.AddWithValue("$utc", nowUtc);
                hsnCmd.ExecuteNonQuery();
                learnedHsn++;
            }

            var diffsJson = BuildDiffsJson(scan?.PayloadJson ?? string.Empty, mapped, originalOcrName, canonicalName, mode);
            using (var corrCmd = conn.CreateCommand())
            {
                corrCmd.Transaction = tx;
                corrCmd.CommandText = """
                    INSERT INTO supplier_corrections(gstin, invoice_number, field_diffs_json, learned_utc)
                    VALUES ($g, $inv, $diff, $utc);
                    """;
                corrCmd.Parameters.AddWithValue("$g", gstin);
                corrCmd.Parameters.AddWithValue("$inv", (mapped.InvoiceNumber ?? string.Empty).Trim());
                corrCmd.Parameters.AddWithValue("$diff", diffsJson);
                corrCmd.Parameters.AddWithValue("$utc", nowUtc);
                corrCmd.ExecuteNonQuery();
            }

            var clientHash = !string.IsNullOrEmpty(normClient) ? $"client:{normClient}" : string.Empty;
            var existingRuleNode = ReadClientRuleJson(conn, tx, gstin, clientHash);
            var payloadJsonSafe = scan?.PayloadJson ?? string.Empty;
            var origInv = ExtractOriginalInvoiceNumber(payloadJsonSafe);
            var invRule = InferInvoiceNumberRule(origInv, mapped.InvoiceNumber ?? string.Empty, existingRuleNode?["invoiceNumberRule"] as JsonObject);
            var lineRules = MergeLineRules(mapped, existingRuleNode?["savedLineRules"] as JsonArray);
            var origZeroRows = CountOriginalZeroValueRows(payloadJsonSafe);
            var savedZeroRows = mapped.Lines.Count(IsZeroValueFreeMappedLine);
            var prevDropZero = existingRuleNode?["dropZeroValueRows"]?.GetValue<bool?>() ?? false;
            var dropZero = savedZeroRows == 0 && (origZeroRows > 0 || prevDropZero);

            var ruleObj = new JsonObject
            {
                ["clientGstin"] = normClient,
                ["preferredDirection"] = (mapped.Direction ?? string.Empty).Trim(),
                ["preferredRecognitionMode"] = mode,
                ["taxInclusive"] = inferredInclusive == 1,
                ["taxBasisConfirmed"] = taxBasisConfirmed,
                ["creditNoteMode"] = mapped.CreditNoteTotal > 0m ? "deduct_footer" : (existingRuleNode?["creditNoteMode"]?.ToString() ?? string.Empty),
                ["dropZeroValueRows"] = dropZero,
                ["keepZeroValueRows"] = savedZeroRows > 0,
                ["confirmedByUser"] = true,
                ["savedLineRules"] = lineRules
            };
            if (invRule is not null)
                ruleObj["invoiceNumberRule"] = invRule;
            var ruleJson = ruleObj.ToJsonString();

            var hashesToSave = string.IsNullOrEmpty(clientHash) ? new[] { string.Empty } : new[] { clientHash, string.Empty };
            foreach (var hKey in hashesToSave)
            {
                using var ruleCmd = conn.CreateCommand();
                ruleCmd.Transaction = tx;
                ruleCmd.CommandText = """
                    INSERT INTO supplier_layout_rules(
                        supplier_gstin, supplier_name_norm, layout_hash, header_signature,
                        rule_json, source, confidence, hit_count, success_count, created_at, updated_at
                    ) VALUES ($g, $sn, $lh, '', $rj, 'user_confirmed', 0.95, 1, 1, $utc, $utc)
                    ON CONFLICT(supplier_gstin, layout_hash) DO UPDATE SET
                        supplier_name_norm = excluded.supplier_name_norm,
                        rule_json = excluded.rule_json,
                        confidence = 0.98,
                        success_count = supplier_layout_rules.success_count + 1,
                        updated_at = excluded.updated_at;
                    """;
                ruleCmd.Parameters.AddWithValue("$g", gstin);
                ruleCmd.Parameters.AddWithValue("$sn", new string(canonicalName.ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray()));
                ruleCmd.Parameters.AddWithValue("$lh", hKey);
                ruleCmd.Parameters.AddWithValue("$rj", ruleJson);
                ruleCmd.Parameters.AddWithValue("$utc", nowUtc);
                ruleCmd.ExecuteNonQuery();
            }

            var savedLabels = UpsertLearnedRegionLabels(conn, tx, pendingLabels, gstin, nowUtc);
            var (savedFieldRules, savedTableBlueprints) = UpsertConfirmedFieldAndTableBlueprints(
                conn, tx, gstin, mapped, scan?.RawOcr ?? string.Empty,
                taxBasisConfirmed ? (inferredInclusive != 0 ? "Inclusive" : "Exclusive") : string.Empty, nowUtc);
            var savedLogo = UpsertConfirmedSupplierLogo(conn, tx, gstin, canonicalName, scan?.ImagePaths?.FirstOrDefault(), nowUtc);
            tx.Commit();
            var ftNote = (savedFieldRules > 0 || savedTableBlueprints > 0 || savedLogo)
                ? $", {savedFieldRules} field format(s), {savedTableBlueprints} table blueprint(s){(savedLogo ? ", logo saved" : string.Empty)}"
                : string.Empty;
            return savedLabels > 0
                ? $"AI Memory learned {canonicalName} ({gstin}) · {prevCount + 1} confirmation(s), {learnedHsn} HSN, {lineRules.Count} line rule(s){ftNote}, {savedLabels} learned label(s), mode: {mode}."
                : $"AI Memory learned {canonicalName} ({gstin}) · {prevCount + 1} confirmation(s), {learnedHsn} HSN, {lineRules.Count} line rule(s){ftNote}, mode: {mode}.";
        }
    }

    public static void ApplyClientSupplierRules(JsonObject root, string? clientGstin, string? counterpartyGstin)
    {
        var gstin = MobileInvoicePartyIdentityResolver.NormalizeGstin(counterpartyGstin ?? string.Empty);
        if (!MobileInvoicePartyIdentityResolver.ValidGstin(gstin) || !File.Exists(DatabasePath))
            return;
        var normClient = MobileInvoicePartyIdentityResolver.NormalizeGstin(clientGstin ?? string.Empty);
        var clientHash = !string.IsNullOrEmpty(normClient) ? $"client:{normClient}" : string.Empty;

        try
        {
            JsonObject? ruleNode = null;
            lock (Gate)
            {
                using var conn = OpenConnection();
                ruleNode = (!string.IsNullOrEmpty(clientHash) ? ReadClientRuleJson(conn, null, gstin, clientHash) : null)
                           ?? ReadClientRuleJson(conn, null, gstin, string.Empty);
            }
            if (ruleNode is null) return;

            var prefDir = ruleNode["preferredDirection"]?.ToString().Trim();
            var curDir = root["direction"]?.ToString().Trim() ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(prefDir) &&
                (string.IsNullOrWhiteSpace(curDir) || curDir.Equals("Unknown", StringComparison.OrdinalIgnoreCase)))
                root["direction"] = prefDir;

            var prefMode = ruleNode["preferredRecognitionMode"]?.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(prefMode) && string.IsNullOrWhiteSpace(root["recognitionMode"]?.ToString()))
                root["recognitionMode"] = prefMode;

            if (ruleNode["invoiceNumberRule"] is JsonObject invRule)
            {
                var curInv = root["invoiceNumber"]?.ToString().Trim() ?? string.Empty;
                var rewritten = ApplyInvoiceNumberTransform(curInv, invRule);
                if (!string.IsNullOrWhiteSpace(rewritten) && !string.Equals(rewritten, curInv, StringComparison.Ordinal))
                    root["invoiceNumber"] = rewritten;
            }

            if (root["rows"] is JsonArray rows)
            {
                var dropZero = ruleNode["dropZeroValueRows"]?.GetValue<bool?>() ?? false;
                var lineMap = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
                if (ruleNode["savedLineRules"] is JsonArray lineRules)
                {
                    foreach (var item in lineRules.OfType<JsonObject>())
                    {
                        var key = item["lineKey"]?.ToString() ?? string.Empty;
                        if (!string.IsNullOrWhiteSpace(key))
                            lineMap[key] = item;
                    }
                }
                for (var i = rows.Count - 1; i >= 0; i--)
                {
                    if (rows[i] is not JsonObject rObj) continue;
                    var desc = rObj["description"]?.ToString().Trim() ?? string.Empty;
                    var hsn = DigitsOnly(rObj["hsnSac"]?.ToString() ?? string.Empty);
                    var txVal = ParseDec(rObj["taxable"]?.ToString());
                    var ltVal = ParseDec(rObj["lineTotal"]?.ToString());
                    if (dropZero && txVal == 0m && ltVal == 0m && !string.IsNullOrWhiteSpace(desc))
                    {
                        rows.RemoveAt(i);
                        continue;
                    }
                    var kFull = MakeLineKey(desc, hsn);
                    var kDesc = MakeLineKey(desc, string.Empty);
                    var matched = (lineMap.TryGetValue(kFull, out var r1) ? r1 : null)
                                  ?? (!string.IsNullOrWhiteSpace(kDesc) && lineMap.TryGetValue(kDesc, out var r2) ? r2 : null);
                    if (matched is not null)
                    {
                        if (string.IsNullOrWhiteSpace(rObj["unit"]?.ToString()) && !string.IsNullOrWhiteSpace(matched["unit"]?.ToString()))
                            rObj["unit"] = matched["unit"]!.ToString();
                        if (string.IsNullOrWhiteSpace(rObj["stockItem"]?.ToString()) && !string.IsNullOrWhiteSpace(matched["stockItem"]?.ToString()))
                            rObj["stockItem"] = matched["stockItem"]!.ToString();
                        if (string.IsNullOrWhiteSpace(rObj["ledger"]?.ToString()) && !string.IsNullOrWhiteSpace(matched["ledger"]?.ToString()))
                            rObj["ledger"] = matched["ledger"]!.ToString();
                        if (ParseDec(rObj["gstRate"]?.ToString()) <= 0m && ParseDec(matched["gstRate"]?.ToString()) > 0m && txVal > 0m)
                            rObj["gstRate"] = matched["gstRate"]!.ToString();
                    }
                }
            }
        }
        catch { }
    }

    private static JsonObject? ReadClientRuleJson(SqliteConnection conn, SqliteTransaction? tx, string gstin, string layoutHash)
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT rule_json FROM supplier_layout_rules WHERE supplier_gstin = $g AND layout_hash = $lh LIMIT 1;";
        cmd.Parameters.AddWithValue("$g", gstin);
        cmd.Parameters.AddWithValue("$lh", layoutHash);
        var txt = cmd.ExecuteScalar()?.ToString();
        if (string.IsNullOrWhiteSpace(txt)) return null;
        try { return JsonNode.Parse(txt) as JsonObject; } catch { return null; }
    }

    private static string ExtractOriginalInvoiceNumber(string payloadJson)
    {
        try { return JsonNode.Parse(payloadJson)?["invoiceNumber"]?.ToString().Trim() ?? string.Empty; }
        catch { return string.Empty; }
    }

    private static int CountOriginalZeroValueRows(string payloadJson)
    {
        try
        {
            if (JsonNode.Parse(payloadJson)?["rows"] is not JsonArray arr) return 0;
            return arr.OfType<JsonObject>().Count(r =>
                ParseDec(r["taxable"]?.ToString()) == 0m &&
                ParseDec(r["lineTotal"]?.ToString()) == 0m &&
                !string.IsNullOrWhiteSpace(r["description"]?.ToString()));
        }
        catch { return 0; }
    }

    private static bool IsZeroValueFreeMappedLine(MobileInvoiceMappedLine l) =>
        l.Taxable == 0m && l.Cgst == 0m && l.Sgst == 0m && l.Igst == 0m && l.Cess == 0m && l.LineTotal == 0m &&
        !string.IsNullOrWhiteSpace(l.Description);

    private static JsonObject? InferInvoiceNumberRule(string origInv, string savedInv, JsonObject? existing)
    {
        var orig = (origInv ?? string.Empty).Trim();
        var saved = (savedInv ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(orig) && !string.IsNullOrEmpty(saved) && !orig.Equals(saved, StringComparison.OrdinalIgnoreCase))
        {
            if (orig.EndsWith(saved, StringComparison.OrdinalIgnoreCase) && orig.Length > saved.Length)
            {
                var prefix = orig[..^saved.Length];
                var prefixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { prefix, prefix.Trim() + " ", prefix.Trim() + "-", prefix.Trim() + "." };
                if (existing?["stripPrefixes"] is JsonArray arr)
                    foreach (var p in arr) if (!string.IsNullOrEmpty(p?.ToString())) prefixes.Add(p.ToString());
                return new JsonObject
                {
                    ["stripPrefixes"] = new JsonArray(prefixes.Select(p => (JsonNode?)JsonValue.Create(p)).ToArray()),
                    ["digitsOnly"] = saved.All(char.IsDigit),
                    ["exampleFrom"] = orig,
                    ["exampleTo"] = saved
                };
            }
            if (!orig.All(char.IsDigit) && saved.All(char.IsDigit) && new string(orig.Where(char.IsDigit).ToArray()) == saved)
            {
                return new JsonObject
                {
                    ["digitsOnly"] = true,
                    ["exampleFrom"] = orig,
                    ["exampleTo"] = saved
                };
            }
        }
        return existing?.DeepClone() as JsonObject;
    }

    public static string ApplyInvoiceNumberTransform(string rawInv, JsonObject rule)
    {
        var s = (rawInv ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(s)) return s;
        if (rule["stripPrefixes"] is JsonArray prefixes)
        {
            foreach (var pNode in prefixes)
            {
                var p = pNode?.ToString() ?? string.Empty;
                if (!string.IsNullOrEmpty(p) && s.StartsWith(p, StringComparison.OrdinalIgnoreCase))
                {
                    var trimmed = s[p.Length..].TrimStart(' ', '-', ':', '.');
                    if (trimmed.Length > 0) return trimmed;
                }
            }
        }
        if (rule["digitsOnly"]?.GetValue<bool?>() == true)
        {
            var digits = new string(s.Where(char.IsDigit).ToArray());
            if (digits.Length >= 2) return digits;
        }
        return s;
    }

    private static JsonArray MergeLineRules(MobileInvoiceMappedResult mapped, JsonArray? existing)
    {
        var merged = new Dictionary<string, JsonObject>(StringComparer.OrdinalIgnoreCase);
        if (existing is not null)
        {
            foreach (var item in existing.OfType<JsonObject>())
            {
                var k = item["lineKey"]?.ToString() ?? string.Empty;
                if (!string.IsNullOrWhiteSpace(k)) merged[k] = item.DeepClone().AsObject();
            }
        }
        foreach (var l in mapped.Lines)
        {
            var hsn = DigitsOnly(l.HsnSac ?? string.Empty);
            var desc = (l.Description ?? string.Empty).Trim();
            var key = MakeLineKey(desc, hsn);
            if (string.IsNullOrWhiteSpace(key)) continue;
            merged[key] = new JsonObject
            {
                ["lineKey"] = key,
                ["description"] = desc.Length > 80 ? desc[..80] : desc,
                ["hsnSac"] = hsn,
                ["unit"] = l.Unit ?? string.Empty,
                ["gstRate"] = Math.Round(l.GstRate, 2),
                ["stockItem"] = l.StockItem ?? string.Empty,
                ["isZeroValueFree"] = IsZeroValueFreeMappedLine(l)
            };
        }
        var outArr = new JsonArray();
        foreach (var v in merged.Values.TakeLast(120)) outArr.Add(v);
        return outArr;
    }

    private static string MakeLineKey(string desc, string hsn)
    {
        var clean = new string((desc ?? string.Empty).ToUpperInvariant().Where(char.IsLetterOrDigit).ToArray());
        if (clean.Length > 28) clean = clean[..28];
        return string.IsNullOrEmpty(hsn) ? clean : $"{hsn}:{clean}";
    }

    private static string DigitsOnly(string s) => new((s ?? string.Empty).Where(char.IsDigit).ToArray());

    private static decimal ParseDec(string? s)
    {
        var clean = (s ?? string.Empty).Replace(",", string.Empty).Trim();
        return decimal.TryParse(clean, NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : 0m;
    }

    private static string BuildDiffsJson(string payloadJson, MobileInvoiceMappedResult mapped, string originalOcrName, string canonicalName, string mode)
    {
        var changedFields = new Dictionary<string, object?>();
        try
        {
            var outer = JsonNode.Parse(payloadJson)?.AsObject();
            // Prefer pre-Child OCR snapshot if Child UI already overwrote PayloadJson in place
            var root = (outer?["_originalOcrSnapshot"] as JsonObject) ?? outer;
            if (root is not null)
            {
                void DiffStr(string fieldKey, string origVal, string newVal)
                {
                    var o = (origVal ?? string.Empty).Trim();
                    var n = (newVal ?? string.Empty).Trim();
                    if (!string.Equals(o, n, StringComparison.OrdinalIgnoreCase) && (o.Length > 0 || n.Length > 0))
                        changedFields[fieldKey] = new { from = o, to = n };
                }
                void DiffDec(string fieldKey, string? origRaw, decimal newVal, decimal tol = 0.05m)
                {
                    var o = ParseDec(origRaw);
                    if (Math.Abs(o - newVal) > tol)
                        changedFields[fieldKey] = new { from = o, to = newVal };
                }

                DiffStr("invoiceNumber", root["invoiceNumber"]?.ToString() ?? "", mapped.InvoiceNumber ?? "");
                var origDateStr = root["invoiceDate"]?.ToString()?.Trim() ?? "";
                var newDateStr = mapped.InvoiceDate?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? "";
                if (origDateStr.Length > 0 && newDateStr.Length > 0)
                {
                    var normOrigDt = DateTime.TryParse(origDateStr, CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsedO)
                        ? parsedO.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
                        : origDateStr;
                    DiffStr("invoiceDate", normOrigDt, newDateStr);
                }
                DiffStr("counterpartyName", originalOcrName, canonicalName);
                var origCpGstin = root["counterparty"]?["gstin"]?.ToString() ?? "";
                DiffStr("counterpartyGstin", origCpGstin, mapped.CounterpartyGstin ?? "");
                DiffStr("direction", root["direction"]?.ToString() ?? "", mapped.Direction ?? "");
                DiffStr("placeOfSupply", root["placeOfSupply"]?.ToString() ?? "", mapped.PlaceOfSupply ?? "");
                DiffDec("taxableTotal", root["taxableTotal"]?.ToString(), mapped.TaxableTotal);
                DiffDec("cgstTotal", root["cgstTotal"]?.ToString(), mapped.CgstTotal);
                DiffDec("sgstTotal", root["sgstTotal"]?.ToString(), mapped.SgstTotal);
                DiffDec("igstTotal", root["igstTotal"]?.ToString(), mapped.IgstTotal);
                DiffDec("cessTotal", root["cessTotal"]?.ToString(), mapped.CessTotal);
                DiffDec("creditNoteTotal", root["creditNoteTotal"]?.ToString(), mapped.CreditNoteTotal);
                DiffDec("postTaxDiscountTotal", root["postTaxDiscountTotal"]?.ToString(), mapped.PostTaxDiscountTotal);
                DiffDec("otherCharges", root["otherCharges"]?.ToString(), mapped.OtherCharges);
                DiffDec("roundOff", root["roundOff"]?.ToString(), mapped.RoundOff, 0.02m);
                DiffDec("invoiceTotal", root["invoiceTotal"]?.ToString(), mapped.InvoiceTotal);
                var origRowCnt = (root["rows"] as JsonArray)?.Count ?? 0;
                if (origRowCnt > 0 && origRowCnt != mapped.Lines.Count)
                    changedFields["lineCount"] = new { from = origRowCnt, to = mapped.Lines.Count };
            }
        }
        catch { }

        return JsonSerializer.Serialize(new
        {
            originalOcrName,
            verifiedName = canonicalName,
            direction = mapped.Direction,
            recognitionMode = mode,
            lineCount = mapped.Lines.Count,
            invoiceTotal = mapped.InvoiceTotal,
            taxableTotal = mapped.TaxableTotal,
            changedFields
        });
    }

    private static (int FieldsSaved, int TablesSaved) UpsertConfirmedFieldAndTableBlueprints(
        SqliteConnection conn,
        SqliteTransaction tx,
        string gstin,
        MobileInvoiceMappedResult mapped,
        string rawOcr,
        string taxBasis,
        string nowUtc)
    {
        var fieldsSaved = 0;
        var tablesSaved = 0;
        try
        {
            void SaveFieldRule(string fieldKey, string mask, string regex, string dateFmt, string style, string presence, string preferred, string sample, int minLen = 0, int maxLen = 0)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO supplier_field_rules (
                        supplier_gstin, field_key, format_mask, format_regex, date_format,
                        presentation_style, expected_presence, preferred_value, sample_value,
                        anchor_label, min_len, max_len, hit_count, updated_utc
                    ) VALUES ($g, $fk, $mask, $rgx, $df, $st, $ep, $pv, $sv, '', $minl, $maxl, 1, $utc)
                    ON CONFLICT(supplier_gstin, field_key) DO UPDATE SET
                        format_mask = CASE WHEN excluded.format_mask <> '' THEN excluded.format_mask ELSE supplier_field_rules.format_mask END,
                        format_regex = CASE WHEN excluded.format_regex <> '' THEN excluded.format_regex ELSE supplier_field_rules.format_regex END,
                        date_format = CASE WHEN excluded.date_format <> '' THEN excluded.date_format ELSE supplier_field_rules.date_format END,
                        presentation_style = CASE WHEN excluded.presentation_style <> '' THEN excluded.presentation_style ELSE supplier_field_rules.presentation_style END,
                        expected_presence = excluded.expected_presence,
                        preferred_value = CASE WHEN excluded.preferred_value <> '' THEN excluded.preferred_value ELSE supplier_field_rules.preferred_value END,
                        sample_value = excluded.sample_value,
                        min_len = CASE WHEN supplier_field_rules.min_len > 0 AND excluded.min_len > 0 THEN MIN(supplier_field_rules.min_len, excluded.min_len) ELSE excluded.min_len END,
                        max_len = CASE WHEN supplier_field_rules.max_len > 0 AND excluded.max_len > 0 THEN MAX(supplier_field_rules.max_len, excluded.max_len) ELSE excluded.max_len END,
                        hit_count = supplier_field_rules.hit_count + 1,
                        updated_utc = excluded.updated_utc;
                    """;
                cmd.Parameters.AddWithValue("$g", gstin);
                cmd.Parameters.AddWithValue("$fk", fieldKey);
                cmd.Parameters.AddWithValue("$mask", mask);
                cmd.Parameters.AddWithValue("$rgx", regex);
                cmd.Parameters.AddWithValue("$df", dateFmt);
                cmd.Parameters.AddWithValue("$st", style);
                cmd.Parameters.AddWithValue("$ep", presence);
                cmd.Parameters.AddWithValue("$pv", preferred);
                cmd.Parameters.AddWithValue("$sv", sample);
                cmd.Parameters.AddWithValue("$minl", minLen);
                cmd.Parameters.AddWithValue("$maxl", maxLen);
                cmd.Parameters.AddWithValue("$utc", nowUtc);
                cmd.ExecuteNonQuery();
                fieldsSaved++;
            }

            var inv = (mapped.InvoiceNumber ?? string.Empty).Trim();
            if (inv.Length > 0)
            {
                var maskChars = inv.Select(ch => char.IsLetter(ch) ? 'A' : (char.IsDigit(ch) ? '9' : ch)).ToArray();
                var rgx = "^" + string.Concat(inv.Select(ch => char.IsLetter(ch) ? "[A-Za-z]" : (char.IsDigit(ch) ? "\\d" : System.Text.RegularExpressions.Regex.Escape(ch.ToString())))) + "$";
                SaveFieldRule("invoiceNumber", new string(maskChars), rgx, "", "upper_preserve_sep", "required", "", inv, Math.Max(2, inv.Length - 2), inv.Length + 2);
            }
            if (mapped.InvoiceDate.HasValue)
            {
                var df = System.Text.RegularExpressions.Regex.IsMatch(rawOcr ?? "", @"\b\d{1,2}[-/\s](?:Jan|Feb|Mar|Apr|May|Jun|Jul|Aug|Sep|Oct|Nov|Dec)", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
                    ? "DD-MMM-YYYY"
                    : "DD/MM/YYYY";
                SaveFieldRule("invoiceDate", "9999-99-99", @"^\d{4}-\d{2}-\d{2}$", df, "iso_date", "required", "", mapped.InvoiceDate.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), 10, 10);
            }
            SaveFieldRule("seller.gstin", "99AAAAA9999AAZ*", @"^[0-3]\d[A-Z]{5}\d{4}[A-Z][1-9A-Z]Z[0-9A-Z]$", "", "upper_15_gstin", "required", gstin, gstin, 15, 15);
            if (!string.IsNullOrWhiteSpace(mapped.CounterpartyName))
                SaveFieldRule("seller.name", "TEXT", "", "", "canonical_party_name", "required", mapped.CounterpartyName.Trim(), mapped.CounterpartyName.Trim());
            if (!string.IsNullOrWhiteSpace(mapped.PlaceOfSupply))
                SaveFieldRule("placeOfSupply", "STATE", "", "", "state_code_name", "optional", mapped.PlaceOfSupply.Trim(), mapped.PlaceOfSupply.Trim());
            if (!string.IsNullOrWhiteSpace(taxBasis))
                SaveFieldRule("taxBasis", "ENUM", "", "", taxBasis, "required", taxBasis, taxBasis);
            SaveFieldRule("reverseCharge", "BOOL", "", "", mapped.ReverseCharge ? "Y" : "N", "optional", mapped.ReverseCharge ? "Y" : "N", mapped.ReverseCharge ? "Y" : "N");
            SaveFieldRule("roundOff", "SIGNED_2DP", @"^-?\d+(?:\.\d{1,2})?$", "", "signed_2dp_max_2", "optional", "", mapped.RoundOff.ToString("0.00", CultureInfo.InvariantCulture));
            if (mapped.CreditNoteTotal > 0m)
                SaveFieldRule("creditNoteTotal", "AMOUNT_2DP", "", "", "standard_2dp", "expected_when_present", "", mapped.CreditNoteTotal.ToString("0.00", CultureInfo.InvariantCulture));
            if (mapped.PostTaxDiscountTotal > 0m)
                SaveFieldRule("postTaxDiscountTotal", "AMOUNT_2DP", "", "", "standard_2dp", "expected_when_present", "", mapped.PostTaxDiscountTotal.ToString("0.00", CultureInfo.InvariantCulture));
            if (mapped.OtherCharges != 0m)
                SaveFieldRule("otherCharges", "AMOUNT_2DP", "", "", "standard_2dp", "expected_when_present", "", mapped.OtherCharges.ToString("0.00", CultureInfo.InvariantCulture));

            // Automatically analyze and save HTML Table Blueprints from confirmed RawOcr!
            if (!string.IsNullOrWhiteSpace(rawOcr) && rawOcr.Contains("<table", StringComparison.OrdinalIgnoreCase))
            {
                var tblMatches = System.Text.RegularExpressions.Regex.Matches(rawOcr, @"<table\b[^>]*>(.*?)</table>", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
                foreach (System.Text.RegularExpressions.Match tm in tblMatches)
                {
                    var trMatches = System.Text.RegularExpressions.Regex.Matches(tm.Groups[1].Value, @"<tr\b[^>]*>(.*?)</tr>", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline);
                    if (trMatches.Count < 2) continue;
                    var parsedRows = new List<List<string>>();
                    foreach (System.Text.RegularExpressions.Match trm in trMatches)
                    {
                        var cells = System.Text.RegularExpressions.Regex.Matches(trm.Groups[1].Value, @"<t[hd]\b[^>]*>(.*?)</t[hd]>", System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.Singleline)
                            .Select(cm => System.Net.WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Replace(cm.Groups[1].Value, "<[^>]+>", " ")).Trim())
                            .ToList();
                        if (cells.Any(c => c.Length > 0)) parsedRows.Add(cells);
                    }
                    if (parsedRows.Count < 2) continue;
                    var hdrs = (parsedRows[0].Count <= 2 && parsedRows.Count >= 3 && parsedRows[1].Count >= 4) ? parsedRows[1] : parsedRows[0];
                    var bodyCount = Math.Max(1, parsedRows.Count - 1);
                    var hdrBlob = string.Join(" ", hdrs).ToLowerInvariant();
                    var role = "other";
                    if ((hdrBlob.Contains("credit note") || hdrBlob.Contains("cr note")) && !hdrBlob.Contains("hsn") && !hdrBlob.Contains("taxable"))
                        role = "credit_note_deduction";
                    else if ((hdrBlob.Contains("freight") || hdrBlob.Contains("tcs") || hdrBlob.Contains("other charges")) && !hdrBlob.Contains("hsn"))
                        role = "charges_tcs";
                    else if ((hdrBlob.Contains("particulars") && hdrBlob.Contains("credit note amt")) || (hdrBlob.Contains("hsn") && hdrBlob.Contains("taxable") && !hdrBlob.Contains("item name") && !hdrBlob.Contains("product") && !hdrBlob.Contains("qty")))
                        role = "tax_slab_summary";
                    else if (hdrs.Count >= 4 && (hdrBlob.Contains("description") || hdrBlob.Contains("product") || hdrBlob.Contains("item") || hdrBlob.Contains("hsn")) && (hdrBlob.Contains("taxable") || hdrBlob.Contains("net") || hdrBlob.Contains("gross") || hdrBlob.Contains("rate") || hdrBlob.Contains("amount")))
                        role = "line_items";
                    if (role == "other") continue;

                    var taxLayout = hdrBlob.Contains("igst") ? "igst" : (hdrBlob.Contains("cgst") || hdrBlob.Contains("sgst") ? "split_cgst_sgst" : (hdrBlob.Contains("gst") ? "combined_gst" : "none"));
                    var hasFooter = parsedRows.TakeLast(3).Any(r => r.Take(2).Any(c => c.StartsWith("Total", StringComparison.OrdinalIgnoreCase)));
                    var sigRaw = string.Join("|", hdrs.Select(h => new string(h.ToLowerInvariant().Where(c => char.IsLetterOrDigit(c) || c == '%').ToArray())));
                    var sigHash = Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(sigRaw))).ToLowerInvariant()[..12];

                    using var tbCmd = conn.CreateCommand();
                    tbCmd.Transaction = tx;
                    tbCmd.CommandText = """
                        INSERT INTO supplier_table_blueprints (
                            supplier_gstin, table_role, header_signature, col_count,
                            headers_json, col_map_json, tax_layout, discount_cols_json,
                            tax_basis, required_on_invoice, has_total_footer, min_rows_seen,
                            hit_count, updated_utc
                        ) VALUES ($g, $role, $sig, $cc, $hj, '{}', $tl, '[]', $tb, 0, $hf, $mr, 1, $utc)
                        ON CONFLICT(supplier_gstin, table_role, header_signature) DO UPDATE SET
                            col_count = excluded.col_count,
                            headers_json = excluded.headers_json,
                            tax_layout = excluded.tax_layout,
                            tax_basis = CASE WHEN excluded.tax_basis <> '' THEN excluded.tax_basis ELSE supplier_table_blueprints.tax_basis END,
                            has_total_footer = CASE WHEN excluded.has_total_footer = 1 THEN 1 ELSE supplier_table_blueprints.has_total_footer END,
                            min_rows_seen = MIN(supplier_table_blueprints.min_rows_seen, excluded.min_rows_seen),
                            hit_count = supplier_table_blueprints.hit_count + 1,
                            required_on_invoice = CASE WHEN supplier_table_blueprints.hit_count + 1 >= 2 THEN 1 ELSE supplier_table_blueprints.required_on_invoice END,
                            updated_utc = excluded.updated_utc;
                        """;
                    tbCmd.Parameters.AddWithValue("$g", gstin);
                    tbCmd.Parameters.AddWithValue("$role", role);
                    tbCmd.Parameters.AddWithValue("$sig", sigHash);
                    tbCmd.Parameters.AddWithValue("$cc", hdrs.Count);
                    tbCmd.Parameters.AddWithValue("$hj", JsonSerializer.Serialize(hdrs));
                    tbCmd.Parameters.AddWithValue("$tl", taxLayout);
                    tbCmd.Parameters.AddWithValue("$tb", taxBasis);
                    tbCmd.Parameters.AddWithValue("$hf", hasFooter ? 1 : 0);
                    tbCmd.Parameters.AddWithValue("$mr", bodyCount);
                    tbCmd.Parameters.AddWithValue("$utc", nowUtc);
                    tbCmd.ExecuteNonQuery();
                    tablesSaved++;
                }
            }
        }
        catch { }
        return (fieldsSaved, tablesSaved);
    }

    private static string ExtractOriginalPartyName(string payloadJson, string direction)
    {
        try
        {
            var root = JsonNode.Parse(payloadJson)?.AsObject();
            if (root is null) return string.Empty;
            var role = direction.Equals("Sales", StringComparison.OrdinalIgnoreCase) ? "buyer" : "seller";
            var val = root[role]?["name"]?.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(val)) return val;
            return root["counterparty"]?["name"]?.ToString().Trim() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static string CanonicalizeAgentName(string? agentName)
    {
        var raw = (agentName ?? string.Empty).Trim().ToLowerInvariant();
        return raw switch
        {
            "supplier" or "supplieridentity" or "supplier_identity" => "supplier_identity",
            "buyer" or "buyerdirection" or "buyer_direction" => "buyer_direction",
            "header" or "invoiceheader" or "invoice_header" => "invoice_header",
            "qr" or "qrauthority" or "qr_authority" => "qr_authority",
            "lineitems" or "line_items" or "items" => "line_items",
            "hsn" or "hsnclassification" or "hsn_classification" => "hsn_classification",
            "tax" or "taxsummary" or "tax_summary_slab" => "tax_summary_slab",
            "discount" or "discountcharges" or "discount_charges" => "discount_charges",
            "roundoff" or "round_off" or "rounding" => "round_off",
            "totals" or "totalswords" or "totals_words" => "totals_words",
            _ => raw
        };
    }

    private static bool IsNoisePromptLabel(string? labelText)
    {
        var raw = (labelText ?? string.Empty).Trim();
        if (raw.Length < 2 || raw.Length > 70)
            return true;
        if (raw.Count(c => c == '/') >= 2)
            return true;
        var low = raw.ToLowerInvariant();
        return low.Contains("discount / scheme", StringComparison.Ordinal)
            || low.Contains("credit note / round", StringComparison.Ordinal)
            || low.Contains("discount / round", StringComparison.Ordinal)
            || low.Contains("tax summary /", StringComparison.Ordinal)
            || low.Contains("totals / words", StringComparison.Ordinal);
    }

    private static string NormalizeLabelNorm(string? labelText)
    {
        if (string.IsNullOrWhiteSpace(labelText)) return string.Empty;
        return new string(labelText.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
    }

    private static string PadLabelTokens(string? labelText)
    {
        if (string.IsNullOrWhiteSpace(labelText)) return "  ";
        var chars = labelText.ToLowerInvariant().Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray();
        var collapsed = string.Join(' ', new string(chars).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        return $" {collapsed} ";
    }

    internal static bool IsConflictingCanonicalOwner(string labelText, string requestedAgent, out string ownerAgent)
    {
        ownerAgent = string.Empty;
        var req = CanonicalizeAgentName(requestedAgent);
        var padded = PadLabelTokens(labelText);
        if (string.IsNullOrWhiteSpace(padded))
            return false;

        if (padded.Contains(" round off ", StringComparison.Ordinal) ||
            padded.Contains(" roundoff ", StringComparison.Ordinal) ||
            padded.Contains(" rounding ", StringComparison.Ordinal))
        {
            ownerAgent = "round_off";
            return !req.Equals("round_off", StringComparison.Ordinal);
        }

        string[] totalsTokens =
        [
            " net payable ", " net amount payable ", " grand total ", " invoice total ",
            " total invoice value ", " total amount payable ", " amount in words ", " amount chargeable "
        ];
        if (totalsTokens.Any(t => padded.Contains(t, StringComparison.Ordinal)))
        {
            ownerAgent = "totals_words";
            return !req.Equals(ownerAgent, StringComparison.Ordinal);
        }

        string[] taxTokens =
        [
            " taxable value ", " taxable amt ", " taxable amount ",
            " cgst ", " sgst ", " igst ", " utgst ", " tax amount ", " total tax "
        ];
        if (taxTokens.Any(t => padded.Contains(t, StringComparison.Ordinal)))
        {
            ownerAgent = "tax_summary_slab";
            return !(req.Equals("tax_summary_slab", StringComparison.Ordinal) || req.Equals("line_items", StringComparison.Ordinal));
        }

        string[] headerTokens =
        [
            " invoice no ", " invoice number ", " bill no ", " bill number ", " invoice date ", " bill date "
        ];
        if (headerTokens.Any(t => padded.Contains(t, StringComparison.Ordinal)))
        {
            ownerAgent = "invoice_header";
            return !req.Equals(ownerAgent, StringComparison.Ordinal);
        }

        string[] qrTokens = [" irn ", " ack no ", " ack number ", " ack date "];
        if (qrTokens.Any(t => padded.Contains(t, StringComparison.Ordinal)))
        {
            ownerAgent = "qr_authority";
            return !req.Equals(ownerAgent, StringComparison.Ordinal);
        }

        string[] hsnTokens = [" hsn ", " hsn sac ", " sac "];
        if (hsnTokens.Any(t => padded.Contains(t, StringComparison.Ordinal)))
        {
            ownerAgent = "hsn_classification";
            return !(req.Equals("hsn_classification", StringComparison.Ordinal) ||
                     req.Equals("tax_summary_slab", StringComparison.Ordinal) ||
                     req.Equals("line_items", StringComparison.Ordinal));
        }

        return false;
    }

    public static List<PendingLearnedLabelEntry> ExtractPendingLearnedLabels(string? payloadJson)
    {
        var result = new List<PendingLearnedLabelEntry>();
        if (string.IsNullOrWhiteSpace(payloadJson))
            return result;

        try
        {
            if (JsonNode.Parse(payloadJson) is not JsonObject root || root["pendingLearnedLabels"] is not JsonArray arr)
                return result;

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in arr.OfType<JsonObject>())
            {
                var agent = CanonicalizeAgentName(item["agentName"]?.ToString());
                var labelText = (item["labelText"]?.ToString() ?? string.Empty).Trim();
                var labelNorm = NormalizeLabelNorm(item["labelNorm"]?.ToString());
                if (string.IsNullOrEmpty(labelNorm))
                    labelNorm = NormalizeLabelNorm(labelText);

                if (string.IsNullOrWhiteSpace(agent) || string.IsNullOrWhiteSpace(labelText) || labelNorm.Length < 3)
                    continue;
                if (IsNoisePromptLabel(labelText) || labelNorm.All(char.IsDigit))
                    continue;

                var fieldRole = (item["fieldRole"]?.ToString() ?? string.Empty).Trim();
                var userHint = (item["userHint"]?.ToString() ?? string.Empty).Trim();
                var discountMode = (item["discountMode"]?.ToString() ?? string.Empty).Trim();
                var dedupKey = $"{agent}|{fieldRole}|{labelNorm}";
                if (seen.Add(dedupKey))
                    result.Add(new PendingLearnedLabelEntry(agent, fieldRole, labelText, labelNorm, userHint, discountMode));
            }
        }
        catch { /* Ignore malformed pending labels payload. */ }

        return result;
    }

    private static int UpsertLearnedRegionLabels(
        SqliteConnection conn,
        SqliteTransaction tx,
        IReadOnlyList<PendingLearnedLabelEntry> pending,
        string supplierGstin,
        string nowUtc)
    {
        if (pending.Count == 0)
            return 0;

        var normSupplier = MobileInvoicePartyIdentityResolver.NormalizeGstin(supplierGstin ?? string.Empty);
        var hasValidSupplier = MobileInvoicePartyIdentityResolver.ValidGstin(normSupplier);
        var committed = 0;

        foreach (var entry in pending)
        {
            if (IsNoisePromptLabel(entry.LabelText) || IsConflictingCanonicalOwner(entry.LabelText, entry.AgentName, out _))
                continue;

            var scopes = hasValidSupplier
                ? new[] { ("global", string.Empty), ("supplier", normSupplier) }
                : new[] { ("global", string.Empty) };

            foreach (var (scope, sGstin) in scopes)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO learned_region_labels(
                        scope, supplier_gstin, agent_name, field_role, label_text, label_norm,
                        user_hint, discount_mode, hit_count, created_at, updated_at
                    ) VALUES ($sc, $sg, $ag, $fr, $lt, $ln, $uh, $dm, 1, $utc, $utc)
                    ON CONFLICT(scope, supplier_gstin, agent_name, field_role, label_norm) DO UPDATE SET
                        label_text = excluded.label_text,
                        user_hint = CASE WHEN excluded.user_hint <> '' THEN excluded.user_hint ELSE learned_region_labels.user_hint END,
                        discount_mode = CASE WHEN excluded.discount_mode <> '' THEN excluded.discount_mode ELSE learned_region_labels.discount_mode END,
                        hit_count = learned_region_labels.hit_count + 1,
                        updated_at = excluded.updated_at;
                    """;
                cmd.Parameters.AddWithValue("$sc", scope);
                cmd.Parameters.AddWithValue("$sg", sGstin);
                cmd.Parameters.AddWithValue("$ag", entry.AgentName);
                cmd.Parameters.AddWithValue("$fr", entry.FieldRole);
                cmd.Parameters.AddWithValue("$lt", entry.LabelText);
                cmd.Parameters.AddWithValue("$ln", entry.LabelNorm);
                cmd.Parameters.AddWithValue("$uh", entry.UserHint);
                cmd.Parameters.AddWithValue("$dm", entry.DiscountMode);
                cmd.Parameters.AddWithValue("$utc", nowUtc);
                cmd.ExecuteNonQuery();
            }

            committed++;
        }

        return committed;
    }

    public static (int SupplierRows, int GlobalRows) GetLearnedRegionLabelCounts(string? supplierGstin = null)
    {
        if (!File.Exists(DatabasePath))
            return (0, 0);

        var norm = MobileInvoicePartyIdentityResolver.NormalizeGstin(supplierGstin ?? string.Empty);
        try
        {
            lock (Gate)
            {
                using var conn = OpenConnection();
                using var sCmd = conn.CreateCommand();
                if (!string.IsNullOrEmpty(norm))
                {
                    sCmd.CommandText = "SELECT COUNT(*) FROM learned_region_labels WHERE scope = 'supplier' AND supplier_gstin = $g;";
                    sCmd.Parameters.AddWithValue("$g", norm);
                }
                else
                {
                    sCmd.CommandText = "SELECT COUNT(*) FROM learned_region_labels WHERE scope = 'supplier';";
                }
                var supCnt = Convert.ToInt32(sCmd.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);

                using var gCmd = conn.CreateCommand();
                gCmd.CommandText = "SELECT COUNT(*) FROM learned_region_labels WHERE scope = 'global';";
                var globCnt = Convert.ToInt32(gCmd.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture);
                return (supCnt, globCnt);
            }
        }
        catch
        {
            return (0, 0);
        }
    }

    public static void SyncPartyLedgerMapping(
        long clientId,
        string? financialYear,
        string module,
        IEnumerable<(string SourceName, string SourceGstin, string TargetLedgerName)> rules)
    {
        if (rules is null) return;
        var normModule = (module ?? string.Empty).Trim().Equals("Sales", StringComparison.OrdinalIgnoreCase)
            ? "Sales"
            : "Purchase";
        var fy = (financialYear ?? string.Empty).Trim();
        var nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);

        try
        {
            lock (Gate)
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();
                foreach (var (rawSourceName, rawSourceGstin, rawTargetName) in rules)
                {
                    var sourceName = AccountingText.CleanWhitespace(rawSourceName);
                    var sourceKey = TallyMasterIdentity.Key(sourceName);
                    var normGstin = PartyLedgerMatcher.NormalizeGstin(rawSourceGstin);
                    if (!PartyLedgerMatcher.IsValidGstin(normGstin)) normGstin = string.Empty;
                    var target = (rawTargetName ?? string.Empty).Trim();
                    if (target.Length == 0 || (sourceKey.Length == 0 && normGstin.Length == 0))
                        continue;

                    using var cmd = conn.CreateCommand();
                    cmd.Transaction = tx;
                    cmd.CommandText = """
                        INSERT INTO party_name_aliases(
                            client_id, financial_year, module, source_key, source_name, source_gstin, target_ledger_name, updated_utc
                        ) VALUES ($cid, $fy, $mod, $skey, $sname, $sgst, $target, $utc)
                        ON CONFLICT(client_id, financial_year, module, source_key, source_gstin) DO UPDATE SET
                            source_name = excluded.source_name,
                            target_ledger_name = excluded.target_ledger_name,
                            updated_utc = excluded.updated_utc;
                        """;
                    cmd.Parameters.AddWithValue("$cid", clientId);
                    cmd.Parameters.AddWithValue("$fy", fy);
                    cmd.Parameters.AddWithValue("$mod", normModule);
                    cmd.Parameters.AddWithValue("$skey", sourceKey);
                    cmd.Parameters.AddWithValue("$sname", sourceName);
                    cmd.Parameters.AddWithValue("$sgst", normGstin);
                    cmd.Parameters.AddWithValue("$target", target);
                    cmd.Parameters.AddWithValue("$utc", nowUtc);
                    cmd.ExecuteNonQuery();

                    if (normGstin.Length == 15)
                    {
                        using var upProfile = conn.CreateCommand();
                        upProfile.Transaction = tx;
                        upProfile.CommandText = "UPDATE supplier_profiles SET canonical_name = $target WHERE gstin = $g;";
                        upProfile.Parameters.AddWithValue("$target", target);
                        upProfile.Parameters.AddWithValue("$g", normGstin);
                        upProfile.ExecuteNonQuery();
                    }
                }
                tx.Commit();
            }
        }
        catch { /* Best-effort alias sync. */ }
    }

    public static string LookupMappedName(
        long clientId,
        string? financialYear,
        string module,
        string? sourceName,
        string? sourceGstin)
    {
        if (!File.Exists(DatabasePath))
            return string.Empty;

        var normModule = (module ?? string.Empty).Trim().Equals("Sales", StringComparison.OrdinalIgnoreCase)
            ? "Sales"
            : "Purchase";
        var fy = (financialYear ?? string.Empty).Trim();
        var sourceKey = TallyMasterIdentity.Key(sourceName);
        var normGstin = PartyLedgerMatcher.NormalizeGstin(sourceGstin);
        if (!PartyLedgerMatcher.IsValidGstin(normGstin)) normGstin = string.Empty;
        if (sourceKey.Length == 0 && normGstin.Length == 0)
            return string.Empty;

        try
        {
            lock (Gate)
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT target_ledger_name
                    FROM party_name_aliases
                    WHERE (client_id = $cid OR client_id = 0)
                      AND ($fy = '' OR financial_year = $fy OR financial_year = '')
                      AND module = $mod COLLATE NOCASE
                      AND (
                            ($skey <> '' AND $sgst <> '' AND source_key = $skey COLLATE NOCASE AND source_gstin = $sgst COLLATE NOCASE)
                         OR ($skey <> '' AND source_key = $skey COLLATE NOCASE AND source_gstin = '')
                         OR ($sgst <> '' AND source_gstin = $sgst COLLATE NOCASE)
                      )
                    ORDER BY
                      CASE WHEN client_id = $cid THEN 0 ELSE 1 END,
                      CASE WHEN financial_year = $fy AND $fy <> '' THEN 0 WHEN financial_year = '' THEN 1 ELSE 2 END,
                      CASE WHEN $skey <> '' AND $sgst <> '' AND source_key = $skey COLLATE NOCASE AND source_gstin = $sgst COLLATE NOCASE THEN 0
                           WHEN $skey <> '' AND source_key = $skey COLLATE NOCASE THEN 1
                           ELSE 2 END,
                      updated_utc DESC
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("$cid", clientId);
                cmd.Parameters.AddWithValue("$fy", fy);
                cmd.Parameters.AddWithValue("$mod", normModule);
                cmd.Parameters.AddWithValue("$skey", sourceKey);
                cmd.Parameters.AddWithValue("$sgst", normGstin);
                return (cmd.ExecuteScalar()?.ToString() ?? string.Empty).Trim();
            }
        }
        catch
        {
            return string.Empty;
        }
    }

    public static void RetargetPartyAlias(
        long clientId,
        string? financialYear,
        string? oldTargetName,
        string? newTargetName)
    {
        var oldClean = AccountingText.CleanWhitespace(oldTargetName);
        var newClean = AccountingText.CleanWhitespace(newTargetName);
        var oldKey = TallyMasterIdentity.Key(oldClean);
        if (oldKey.Length == 0 || newClean.Length == 0 || !File.Exists(DatabasePath))
            return;

        var fy = (financialYear ?? string.Empty).Trim();
        var nowUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        try
        {
            lock (Gate)
            {
                using var conn = OpenConnection();
                using var tx = conn.BeginTransaction();

                using (var updateAliases = conn.CreateCommand())
                {
                    updateAliases.Transaction = tx;
                    updateAliases.CommandText = """
                        UPDATE party_name_aliases
                        SET target_ledger_name = $newTarget,
                            updated_utc = $utc
                        WHERE ($cid <= 0 OR client_id = $cid OR client_id = 0)
                          AND ($fy = '' OR financial_year = $fy COLLATE NOCASE OR financial_year = '')
                          AND target_ledger_name = $oldTarget COLLATE NOCASE;
                        """;
                    updateAliases.Parameters.AddWithValue("$cid", clientId);
                    updateAliases.Parameters.AddWithValue("$fy", fy);
                    updateAliases.Parameters.AddWithValue("$oldTarget", oldClean);
                    updateAliases.Parameters.AddWithValue("$newTarget", newClean);
                    updateAliases.Parameters.AddWithValue("$utc", nowUtc);
                    updateAliases.ExecuteNonQuery();
                }

                if (!oldClean.Equals(newClean, StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var mod in new[] { "Purchase", "Sales" })
                    {
                        using var upsert = conn.CreateCommand();
                        upsert.Transaction = tx;
                        upsert.CommandText = """
                            INSERT INTO party_name_aliases(
                                client_id, financial_year, module, source_key, source_name, source_gstin, target_ledger_name, updated_utc
                            ) VALUES ($cid, $fy, $mod, $skey, $sname, '', $target, $utc)
                            ON CONFLICT(client_id, financial_year, module, source_key, source_gstin) DO UPDATE SET
                                source_name = excluded.source_name,
                                target_ledger_name = excluded.target_ledger_name,
                                updated_utc = excluded.updated_utc;
                            """;
                        upsert.Parameters.AddWithValue("$cid", clientId);
                        upsert.Parameters.AddWithValue("$fy", fy);
                        upsert.Parameters.AddWithValue("$mod", mod);
                        upsert.Parameters.AddWithValue("$skey", oldKey);
                        upsert.Parameters.AddWithValue("$sname", oldClean);
                        upsert.Parameters.AddWithValue("$target", newClean);
                        upsert.Parameters.AddWithValue("$utc", nowUtc);
                        upsert.ExecuteNonQuery();
                    }
                }

                using (var updateProfiles = conn.CreateCommand())
                {
                    updateProfiles.Transaction = tx;
                    updateProfiles.CommandText = """
                        UPDATE supplier_profiles
                        SET canonical_name = $newTarget
                        WHERE canonical_name = $oldTarget COLLATE NOCASE;
                        """;
                    updateProfiles.Parameters.AddWithValue("$oldTarget", oldClean);
                    updateProfiles.Parameters.AddWithValue("$newTarget", newClean);
                    updateProfiles.ExecuteNonQuery();
                }

                tx.Commit();
            }
        }
        catch { /* Best-effort alias retarget. */ }
    }

    public static int ClearPartyAliasesForClientYear(long clientId, string? financialYear)
    {
        if (clientId <= 0 || !File.Exists(DatabasePath))
            return 0;

        var fy = (financialYear ?? string.Empty).Trim();
        try
        {
            lock (Gate)
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    DELETE FROM party_name_aliases
                    WHERE client_id = $cid
                      AND ($fy = '' OR financial_year = $fy COLLATE NOCASE);
                    """;
                cmd.Parameters.AddWithValue("$cid", clientId);
                cmd.Parameters.AddWithValue("$fy", fy);
                return cmd.ExecuteNonQuery();
            }
        }
        catch
        {
            return 0;
        }
    }

    public static (string Address, string Pan) LookupSupplierContactByGstin(string? gstin)
    {
        var norm = MobileInvoicePartyIdentityResolver.NormalizeGstin(gstin ?? string.Empty);
        if (!MobileInvoicePartyIdentityResolver.ValidGstin(norm) || !File.Exists(DatabasePath))
            return (string.Empty, string.Empty);

        try
        {
            lock (Gate)
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    SELECT COALESCE(seller_address, ''), COALESCE(seller_pan, '')
                    FROM supplier_profiles
                    WHERE gstin = $gstin COLLATE NOCASE
                    LIMIT 1;
                    """;
                cmd.Parameters.AddWithValue("$gstin", norm);
                using var reader = cmd.ExecuteReader();
                if (!reader.Read())
                    return (string.Empty, string.Empty);
                var address = (reader.IsDBNull(0) ? string.Empty : reader.GetString(0)).Trim();
                var pan = (reader.IsDBNull(1) ? string.Empty : reader.GetString(1)).Trim().ToUpperInvariant();
                return (address, pan);
            }
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    private static string BuildCompactExampleJson(MobileInvoiceMappedResult mapped)
    {
        var sampleRows = mapped.Lines.Take(3).Select(l => new
        {
            description = (l.Description ?? string.Empty).Length > 60 ? l.Description![..60] : (l.Description ?? string.Empty),
            hsnSac = l.HsnSac ?? string.Empty,
            taxable = Math.Round(l.Taxable, 2),
            gstRate = Math.Round(l.GstRate, 2),
            cgst = Math.Round(l.Cgst, 2),
            sgst = Math.Round(l.Sgst, 2),
            igst = Math.Round(l.Igst, 2)
        }).ToArray();

        return JsonSerializer.Serialize(new
        {
            invoiceNumber = mapped.InvoiceNumber ?? string.Empty,
            taxableTotal = Math.Round(mapped.TaxableTotal, 2),
            invoiceTotal = Math.Round(mapped.InvoiceTotal, 2),
            rows = sampleRows
        });
    }

    public static int CarryForwardPartyNameAliases(
        long sourceClientId,
        string sourceFinancialYear,
        long targetClientId,
        string targetFinancialYear)
    {
        if (sourceClientId <= 0 || targetClientId <= 0 ||
            string.IsNullOrWhiteSpace(sourceFinancialYear) ||
            string.IsNullOrWhiteSpace(targetFinancialYear) ||
            !File.Exists(DatabasePath))
            return 0;

        try
        {
            var nowUtc = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
            lock (Gate)
            {
                using var conn = OpenConnection();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    INSERT OR IGNORE INTO party_name_aliases
                    (client_id, financial_year, module, source_key, source_name, source_gstin, target_ledger_name, updated_utc)
                    SELECT $targetClientId, $targetFy, module, source_key, source_name, source_gstin, target_ledger_name, $nowUtc
                    FROM party_name_aliases
                    WHERE client_id = $sourceClientId AND financial_year = $sourceFy;
                    """;
                cmd.Parameters.AddWithValue("$targetClientId", targetClientId);
                cmd.Parameters.AddWithValue("$targetFy", targetFinancialYear.Trim());
                cmd.Parameters.AddWithValue("$nowUtc", nowUtc);
                cmd.Parameters.AddWithValue("$sourceClientId", sourceClientId);
                cmd.Parameters.AddWithValue("$sourceFy", sourceFinancialYear.Trim());
                return Math.Max(0, cmd.ExecuteNonQuery());
            }
        }
        catch
        {
            return 0;
        }
    }

    private static bool UpsertConfirmedSupplierLogo(
        SqliteConnection conn,
        SqliteTransaction tx,
        string gstin,
        string canonicalName,
        string? imagePath,
        string nowUtc)
    {
        if (string.IsNullOrWhiteSpace(gstin) || string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
            return false;
        var ext = Path.GetExtension(imagePath).ToLowerInvariant();
        if (ext is not (".jpg" or ".jpeg" or ".png" or ".bmp" or ".webp"))
            return false;

        try
        {
            using var srcImg = System.Drawing.Image.FromFile(imagePath);
            // Apply EXIF orientation tag if present
            const int exifOrientationId = 0x0112;
            if (srcImg.PropertyIdList.Contains(exifOrientationId))
            {
                var prop = srcImg.GetPropertyItem(exifOrientationId);
                if (prop?.Value is { Length: >= 2 })
                {
                    var orient = BitConverter.ToUInt16(prop.Value, 0);
                    if (orient == 3) srcImg.RotateFlip(System.Drawing.RotateFlipType.Rotate180FlipNone);
                    else if (orient == 6) srcImg.RotateFlip(System.Drawing.RotateFlipType.Rotate90FlipNone);
                    else if (orient == 8) srcImg.RotateFlip(System.Drawing.RotateFlipType.Rotate270FlipNone);
                }
            }

            var w = srcImg.Width;
            var h = srcImg.Height;
            if (w < 80 || h < 80) return false;

            // Crop top-20% left-60% letterhead logo region and resize to max 320px wide PNG
            var cropW = Math.Max(64, (int)Math.Round(w * 0.60));
            var cropH = Math.Max(48, (int)Math.Round(h * 0.20));
            var targetW = Math.Min(320, cropW);
            var targetH = Math.Max(24, (int)Math.Round(cropH * (targetW / (double)cropW)));

            using var thumb = new System.Drawing.Bitmap(targetW, targetH);
            using (var g = System.Drawing.Graphics.FromImage(thumb))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(srcImg, new System.Drawing.Rectangle(0, 0, targetW, targetH), new System.Drawing.Rectangle(0, 0, cropW, cropH), System.Drawing.GraphicsUnit.Pixel);
            }

            // Compute 64-bit dHash (9x8 grayscale horizontal gradient)
            ulong dhashBits = 0;
            using (var small = new System.Drawing.Bitmap(9, 8))
            using (var sg = System.Drawing.Graphics.FromImage(small))
            {
                sg.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBilinear;
                sg.DrawImage(thumb, 0, 0, 9, 8);
                for (var ry = 0; ry < 8; ry++)
                {
                    for (var rx = 0; rx < 8; rx++)
                    {
                        var c1 = small.GetPixel(rx, ry);
                        var c2 = small.GetPixel(rx + 1, ry);
                        var l1 = (c1.R * 299 + c1.G * 587 + c1.B * 114);
                        var l2 = (c2.R * 299 + c2.G * 587 + c2.B * 114);
                        dhashBits = (dhashBits << 1) | (l1 > l2 ? 1UL : 0UL);
                    }
                }
            }
            var dhashHex = dhashBits.ToString("x16", CultureInfo.InvariantCulture);

            byte[] pngBytes;
            using (var ms = new MemoryStream())
            {
                thumb.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                pngBytes = ms.ToArray();
            }

            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO supplier_logos(
                    supplier_gstin, canonical_name, logo_dhash, hsv_hist_json,
                    orb_desc_b64, orb_cols, bbox_norm_json, logo_png_blob, hit_count, updated_utc
                ) VALUES ($g, $name, $dh, '', '', 32, '[0.0,0.0,0.6,0.2]', $blob, 1, $utc)
                ON CONFLICT(supplier_gstin) DO UPDATE SET
                    canonical_name = CASE WHEN excluded.canonical_name <> '' THEN excluded.canonical_name ELSE supplier_logos.canonical_name END,
                    logo_dhash = excluded.logo_dhash,
                    hsv_hist_json = '',
                    orb_desc_b64 = '',
                    logo_png_blob = excluded.logo_png_blob,
                    hit_count = supplier_logos.hit_count + 1,
                    updated_utc = excluded.updated_utc;
                """;
            cmd.Parameters.AddWithValue("$g", gstin);
            cmd.Parameters.AddWithValue("$name", canonicalName ?? string.Empty);
            cmd.Parameters.AddWithValue("$dh", dhashHex);
            cmd.Parameters.AddWithValue("$blob", pngBytes);
            cmd.Parameters.AddWithValue("$utc", nowUtc);
            cmd.ExecuteNonQuery();
            return true;
        }
        catch
        {
            return false;
        }
    }
}
