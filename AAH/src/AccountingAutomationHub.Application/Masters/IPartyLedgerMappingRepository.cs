using AccountingAutomationHub.Domain.Masters;

namespace AccountingAutomationHub.Application.Masters;

public interface IPartyLedgerMappingRepository
{
    void Initialize();
    IReadOnlyList<PartyLedgerMappingRule> GetRules(long clientId, string financialYear, string module);
    void SaveRules(long clientId, string financialYear, string module, IEnumerable<PartyLedgerMappingRule> rules);
    bool DeleteRule(long ruleId);
    long QueuePendingTallyMetadataUpdate(long clientId, string financialYear, string companyKey, MasterRecord enrichedMaster);
    IReadOnlyList<PendingTallyPartyMetadataUpdate> GetPendingTallyMetadataUpdates(long clientId, string financialYear, string companyKey);
    void MarkPendingTallyMetadataUpdateStatus(long id, string status, string lastError = "");
}
