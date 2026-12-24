using System.Text.Json;
using System.Text.Json.Serialization;
using Spiga.Core.Audit;
using Spiga.Core.Security;
using Spiga.Core.Waste;

namespace Spiga.Core.Staff;

// The rules of « À traiter », of the permutation, of the promotion mark, of
// the absence rate and of the waste entry, kept in the settings;
// changed with the right « Paramétrer À traiter et la permutation », each
// change written to the audit log (before / after).
public sealed class RulesService(ISettingsStore settings, IAuditLog audit, TimeProvider clock, ClientInfo client)
{
    private static readonly JsonSerializerOptions Json = new() { Converters = { new JsonStringEnumConverter() } };

    public bool CanManage(Actor actor) => actor.Can(Perm.Regles);

    public async Task<AttentionRules> AttentionAsync()
        => await settings.GetAsync<AttentionRules>(SettingKeys.AttentionRules) ?? new AttentionRules();

    public async Task<PermutationRule> PermutationAsync()
        => await settings.GetAsync<PermutationRule>(SettingKeys.PermutationRule) ?? new PermutationRule();

    public async Task SetAttentionAsync(Actor actor, AttentionRules rules)
    {
        actor.Demand(Perm.Regles);
        if (rules.Problem() is { } problem)
            throw new RuleViolationException(problem);
        rules.Personnel.AbsenceCodes = rules.Personnel.AbsenceCodes.Distinct().Order().ToList();
        var before = await AttentionAsync();
        var (was, now) = (JsonSerializer.Serialize(before, Json), JsonSerializer.Serialize(rules, Json));
        if (was == now)
            return;
        await settings.SetAsync(SettingKeys.AttentionRules, rules, actor.Login);
        await WriteAsync(actor, AuditActions.AttentionRulesChanged, "Règles « À traiter »", was, now);
    }

    public async Task SetPermutationAsync(Actor actor, PermutationRule rule)
    {
        actor.Demand(Perm.Regles);
        var before = await PermutationAsync();
        if (before.SameFunction == rule.SameFunction)
            return;
        await settings.SetAsync(SettingKeys.PermutationRule, rule, actor.Login);
        await WriteAsync(actor, AuditActions.PermutationRuleChanged, "Règle de permutation",
            Describe(before), Describe(rule));
    }

    // Which absences lower the promotion mark (Polyvalence et performance).
    public async Task<PromotionRule> PromotionAsync()
        => await settings.GetAsync<PromotionRule>(SettingKeys.PromotionRule) ?? new PromotionRule();

    public async Task SetPromotionAsync(Actor actor, PromotionRule rule)
    {
        actor.Demand(Perm.Regles);
        if (PromotionRule.MinPostesField.Check(rule.MinPostes) is { } problem)
            throw new RuleViolationException(problem);
        var before = await PromotionAsync();
        if (before.CountSickLeave == rule.CountSickLeave && before.CountWorkAccident == rule.CountWorkAccident && before.MinPostes == rule.MinPostes)
            return;
        await settings.SetAsync(SettingKeys.PromotionRule, rule, actor.Login);
        await WriteAsync(actor, AuditActions.PromotionRuleChanged, "Note de promotion", before.Describe(), rule.Describe());
    }

    // Whether the congés count in « Taux d'absence » (Absences et retards).
    public async Task<AbsenceRateRule> AbsenceRateAsync()
        => await settings.GetAsync<AbsenceRateRule>(SettingKeys.AbsenceRateRule) ?? new AbsenceRateRule();

    public async Task SetAbsenceRateAsync(Actor actor, AbsenceRateRule rule)
    {
        actor.Demand(Perm.Regles);
        var before = await AbsenceRateAsync();
        if (before.CountLeave == rule.CountLeave)
            return;
        await settings.SetAsync(SettingKeys.AbsenceRateRule, rule, actor.Login);
        await WriteAsync(actor, AuditActions.AbsenceRateRuleChanged, "Taux d'absence : congés", before.Describe(), rule.Describe());
    }

    // The quantities to confirm and the postes not started (waste entry).
    public async Task<WasteRule> WasteAsync()
        => await settings.GetAsync<WasteRule>(SettingKeys.WasteRule) ?? new WasteRule();

    public async Task SetWasteAsync(Actor actor, WasteRule rule)
    {
        actor.Demand(Perm.Regles);
        if (rule.Problem() is { } problem)
            throw new RuleViolationException(problem);
        var before = await WasteAsync();
        if (before.Describe() == rule.Describe())
            return;
        await settings.SetAsync(SettingKeys.WasteRule, rule, actor.Login);
        await WriteAsync(actor, AuditActions.WasteRuleChanged, "Saisie des déchets", before.Describe(), rule.Describe());
    }

    private static string Describe(PermutationRule r) => r.SameFunction ? "même fonction obligatoire" : "toutes fonctions";

    private Task WriteAsync(Actor actor, string action, string target, string was, string now)
        => audit.WriteAsync(new AuditEntry
        {
            At = clock.GetLocalNow().DateTime, UserLogin = actor.Login, Module = Modules.VueEnsemble, Action = action,
            Target = target, OldValue = was, NewValue = now, Workstation = client.Workstation,
        });
}
