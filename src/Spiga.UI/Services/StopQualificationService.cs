using System.Globalization;
using Spiga.Core.Security;
using Spiga.Data;
using SpigaDashboards.App.Data;
using SpigaDashboards.App.Models;
using SpigaDashboards.App.Services;

namespace Spiga.UI.Services;

// Maintenance > Qualification des arrêts (web and desktop): the stops of
// today / the last 7 or 30 days that still need a cause, the form that gives
// one (to one stop, or to all the ticked ones) and the pannes declared by hand
// (the counter missed it). Same rules as the former WPF tab (PannesViewModel):
// - a cause given to one poste of a long stop goes to every poste it covers;
// - the postes a long stop runs into later get the cause it already has;
// - a stop lying in a planned stop or maintenance of the calendar is
//   qualified by itself ("Pas de production prévue" / "Maintenance préventive");
//   taken off by a person, that slot does not give it again.
// These last two write new causes under the name « Suivi automatique », when
// the page is opened: they never change a cause already saved, except the end
// of a stop still going on, and never overlap one.
// Read and written through repositories limited to the account's machines;
// an account limited to its team sees and qualifies its team's postes only
// (its part of a long stop; the postes after it follow as above).
public sealed class StopQualificationService(
    IDbConnectionFactory production, AppDbOptions appDb, AppSettings settings, TeamScheduleService teams, TimeProvider clock)
{
    public static readonly string Permission = NativePages.Permission(NativePage.StopQualification);

    // Start of the comment of a cause given from the calendar.
    public const string AutoComment = "Auto (calendrier) : ";

    public static readonly IReadOnlyList<(int Days, string Label)> Periods = new[] { (1, "Aujourd'hui"), (7, "7 jours"), (30, "30 jours") };

    // One opening of the page at a time gives the automatic causes: two at
    // once would each write them.
    private static readonly SemaphoreSlim AutoGate = new(1, 1);

    private DateTime Now => clock.GetLocalNow().DateTime;

    public IReadOnlyList<string> Teams => teams.TeamNames;

    public static string? TeamFor(Actor actor, string? chosen) => actor.Team ?? chosen;

    // The account's lines: active, not hidden, couscous first.
    public async Task<List<Machine>> MachinesAsync(Actor actor)
    {
        var (repository, _) = Repositories(actor, null);
        return (await repository.GetMachinesAsync())
            .Where(m => m.IsActive && !settings.HiddenMachineIds.Contains(m.MachineId))
            .OrderBy(m => Spiga.Core.Plant.Sectors.All.ToList().IndexOf(m.Sector) is var i && i < 0 ? 99 : i).ThenBy(m => m.MachineId)
            .ToList();
    }

    // Postes of the period: from 06:00 of its first production day to now.
    public (DateTime From, DateTime To) Range(int days)
    {
        return StopRules.Range(days, Now);
    }

    public async Task<QualBoard> LoadAsync(Actor actor, ChangeAuthor author, QualFilter filter, CancellationToken cancel = default)
    {
        actor.Demand(Permission);
        var (from, to) = Range(filter.Days);
        var (productionRepo, planning) = Repositories(actor, author);
        var all = await MachinesAsync(actor);
        var machines = filter.MachineId == null ? all : all.Where(m => m.MachineId == filter.MachineId).ToList();
        var names = all.ToDictionary(m => m.MachineId, m => m.MachineName);
        var threshold = Math.Max(1, settings.StopThresholdMinutes);

        List<ProductionStop> stops = new(), micro = new();
        string? productionError = null;
        if (machines.Count > 0)
        {
            try
            {
                var segments = await productionRepo.GetLineSegmentsAsync(machines.Select(m => m.MachineId).ToList(), from, to, cancel);
                stops = StopDetector.Detect(segments, from, to, settings, teams, names);
                // Micro-stops: under the threshold, so not listed; counted for the banner.
                if (threshold > 1)
                    micro = StopDetector.Detect(segments, from, to, settings, teams, names, 1).Where(s => s.NetMinutes < threshold).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                AppLogger.Log("Qualification des arrêts : base de production illisible : " + ex.Message);
                productionError = "Base de production injoignable : les arrêts détectés ne sont pas listés, seules les pannes déclarées le sont.";
            }
        }
        cancel.ThrowIfCancellationRequested();

        var ids = machines.Select(m => m.MachineId).ToHashSet();
        var breaks = BreakSchedule.DayWindows(settings.PlannedBreaks);
        var recent30 = await planning.GetQualificationsAsync(Now.AddDays(-30), Now.AddDays(1));

        var rows = new List<QualRow>();
        await AutoGate.WaitAsync(cancel);
        try
        {
            // Wider than the period: a cause that starts before it can reach into it.
            var saved = (await planning.GetQualificationsAsync(from.AddDays(-1), to.AddHours(1))).Where(q => ids.Contains(q.MachineId)).ToList();
            var matched = StopMatching.Nearest(stops, saved);
            var used = matched.Values.Select(q => q.Id).ToHashSet();
            rows.AddRange(stops.Select(s => RowOf(s, matched.GetValueOrDefault(s))));
            // Every team's stops, the list shows the chosen team's.
            var auto = await GiveAutomaticCausesAsync(planning, rows, saved, from, to, Now);
            if (auto > 0)
                AppLogger.Log($"Qualification des arrêts : {auto} arrêt(s) qualifié(s) par le calendrier");
            // Pannes declared by hand (and causes whose stop the counter no longer shows).
            foreach (var q in saved.Where(q => q.StopStart >= from && !used.Contains(q.Id) && rows.All(r => r.Qualification != q)).ToList())
                rows.Add(RowOf(q, names.GetValueOrDefault(q.MachineId, q.MachineId), saved, breaks));
        }
        finally
        {
            AutoGate.Release();
        }

        return new QualBoard
        {
            Sees = team => StopRules.Sees(actor, Permission, team), From = from, To = to, Threshold = threshold, ProductionError = productionError,
            All = rows, Micro = micro, Recent30 = recent30,
            Components = (await planning.GetDistinctAsync("Component")).Concat(StopCauses.DefaultComponents)
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToList(),
            Technicians = (await planning.GetDistinctAsync("Technician")).Concat(new[] { "Maintenance", "Opérateur de ligne", "Prestataire externe" })
                .Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToList(),
        };
    }

    // A list read before a team was renamed would write the former name back:
    // its rows take today's name of the team that worked the poste.
    private void FollowTeamNames(QualBoard? board)
    {
        foreach (var row in board?.All.Where(r => r.Team != TeamScheduleService.NoTeam && !teams.TeamNames.Contains(r.Team)) ?? Array.Empty<QualRow>())
        {
            row.Team = teams.GetTeamForShift(row.ShiftDate, row.ShiftId);
            if (row.Qualification != null)
                row.Qualification.Team = row.Team;
        }
    }

    // The form's cause given to these stops, each with the other postes of
    // the same stop. Returns how many qualifications were written. All or
    // none: QualificationClashException when somebody gave, changed or took
    // off one of these causes since the board was read. replace: those the
    // user was shown and chose to replace.
    public async Task<int> QualifyAsync(Actor actor, ChangeAuthor author, QualBoard board, IReadOnlyList<QualRow> targets, QualForm form,
        IReadOnlyList<QualificationClash>? replace = null)
    {
        actor.Demand(Permission);
        if (targets.Count == 0)
            throw new RuleViolationException("Choisissez un arrêt dans la liste.");
        var expected = Check(form, targets.Max(t => t.Start));
        FollowTeamNames(board);
        var may = await OwnAsync(actor);
        if (targets.FirstOrDefault(t => !may(t.MachineId, t.Team)) is { } foreign)
            throw new AccessDeniedException(NotYours(foreign));
        var (_, planning) = Repositories(actor, author);
        var causes = new List<(QualRow Row, StopQualification Cause)>();
        var gone = new List<StopQualification>();
        var rows = targets.SelectMany(r => WithSiblings(board, r)).Distinct().Where(r => may(r.MachineId, r.Team)).ToList();
        var ends = await EndsNowAsync(actor, rows);
        foreach (var row in rows)
        {
            var (known, others) = Known(row, replace, may);
            gone.AddRange(others);
            // A copy: refused, the list still shows what is saved.
            var q = QualificationOf(row, known);
            if (ends.TryGetValue(row, out var end))
                q.StopEnd = end;
            Apply(q, form, expected);
            causes.Add((row, q));
        }
        await planning.WriteQualificationsAsync(causes.Select(c => c.Cause).ToList(),
            gone.DistinctBy(q => q.Id).Where(q => causes.All(c => c.Cause.Id != q.Id)).ToList());
        foreach (var (row, q) in causes)
            row.Qualification = q;
        var written = causes.Count;
        AppLogger.Log($"Arrêts qualifiés par {author.Login} : {targets.Count} arrêt(s), {written} poste(s), {form.CauseCode}");
        return written;
    }

    // The list may be old: a stop still going on when it was read has gone on
    // since, or is over. Its end of today; nothing for the others, nor when
    // the production database does not answer (the end of the list is kept).
    private async Task<Dictionary<QualRow, DateTime>> EndsNowAsync(Actor actor, IReadOnlyList<QualRow> rows)
    {
        var ends = new Dictionary<QualRow, DateTime>();
        var now = Now;
        foreach (var run in rows.Where(r => r.IsLive && !r.IsManual && now - r.End > TimeSpan.FromMinutes(1)).GroupBy(r => (r.MachineId, r.RunStart)))
        {
            try
            {
                var from = Postes.Of(run.Key.RunStart).Start;
                var (productionRepo, _) = Repositories(actor, null);
                var segments = await productionRepo.GetLineSegmentsAsync(new[] { run.Key.MachineId }, from, now);
                var stops = StopDetector.Detect(segments, from, now, settings, teams, new Dictionary<string, string>());
                foreach (var row in run)
                    if (stops.Where(s => Math.Abs((s.Start - row.Start).TotalMinutes) <= StopMatching.ToleranceMinutes)
                            .MinBy(s => Math.Abs((s.Start - row.Start).TotalMinutes)) is { } stop)
                        ends[row] = stop.End;
            }
            catch (Exception ex)
            {
                AppLogger.Log($"Qualification : fin de l'arrêt de {run.Key.MachineId} non relue : {ex.Message}");
            }
        }
        return ends;
    }

    // Start and end typed for a panne declared by hand. Before midnight and
    // after is said (NextDay), never guessed: 10:00 to 09:00 typed by mistake
    // was a panne of 23 hours.
    public static (DateTime Start, DateTime End) Times(ManualStop stop)
        => (stop.Date.Date + stop.From, stop.Date.Date.AddDays(stop.NextDay ? 1 : 0) + stop.To);

    // Why these times are refused, null when they can be saved.
    public string? TimesError(ManualStop stop)
    {
        var (start, end) = Times(stop);
        return start > Now ? "La panne ne peut pas commencer dans le futur."
            : end <= start ? (stop.NextDay ? "La fin doit être après le début."
                : "La fin doit être après le début. Si la panne a passé minuit, cochez « finie le lendemain ».")
            : end > Now ? "La fin de la panne est dans le futur : déclarez-la jusqu'à maintenant."
            : null;
    }

    // Length without the planned breaks, as in the list.
    public double NetMinutes(DateTime start, DateTime end)
        => Math.Max(0, (end - start).TotalMinutes - BreakSchedule.OverlapMinutes(BreakSchedule.DayWindows(settings.PlannedBreaks), start, end));

    // A panne the counter did not see, declared by hand on one line: one
    // cause per poste it covers, as a detected stop, so each team has its part.
    public async Task<IReadOnlyList<StopQualification>> DeclareAsync(Actor actor, ChangeAuthor author, IReadOnlyList<Machine> machines, ManualStop stop,
        QualForm form, QualBoard? board = null)
    {
        actor.Demand(Permission);
        var pieces = await PiecesAsync(actor, machines, stop, form, board, Array.Empty<int>());
        var (_, planning) = Repositories(actor, author);
        await WriteDeclaredAsync(planning, machines, pieces, Array.Empty<StopQualification>());
        AppLogger.Log($"Panne déclarée par {author.Login} : {pieces[0].MachineId} {pieces[0].StopStart:g} {pieces[0].CauseCode} ({pieces.Count} poste(s))");
        return pieces;
    }

    // Other times (or line, or cause) for a panne declared by hand.
    public async Task<IReadOnlyList<StopQualification>> ChangeDeclaredAsync(Actor actor, ChangeAuthor author, IReadOnlyList<Machine> machines, QualBoard board,
        QualRow row, ManualStop stop, QualForm form, IReadOnlyList<QualificationClash>? replace = null)
    {
        actor.Demand(Permission);
        if (!row.IsManual)
            throw new RuleViolationException("Seules les heures d'une panne déclarée à la main se modifient.");
        FollowTeamNames(board);
        var may = await OwnAsync(actor);
        var old = WithSiblings(board, row).Where(r => r.Qualification is { Id: > 0 }).OrderBy(r => r.Start).ToList();
        if (old.FirstOrDefault(r => !may(r.MachineId, r.Team)) is { } foreign)
            throw new AccessDeniedException(NotYours(foreign));
        // As shown last: its rows of today, those taken off meanwhile left out.
        var causes = old.SelectMany(r => Known(r, replace, may) is var (known, others) ? others.Append(known) : others).OfType<StopQualification>().DistinctBy(q => q.Id).ToList();
        var pieces = await PiecesAsync(actor, machines, stop, form, board, causes.Select(q => q.Id).ToList());
        var (_, planning) = Repositories(actor, author);
        await WriteDeclaredAsync(planning, machines, pieces, causes);
        foreach (var r in old)
            board.All.Remove(r);
        AppLogger.Log($"Panne déclarée modifiée par {author.Login} : {row.MachineId} {row.Start:g}");
        return pieces;
    }

    // Another cause saved at that time since the check: refused in the same
    // words. The panne being changed was itself changed: the user chooses.
    private async Task WriteDeclaredAsync(PlanningRepository planning, IReadOnlyList<Machine> machines, List<StopQualification> pieces, IReadOnlyList<StopQualification> replaced)
    {
        try
        {
            await planning.WriteQualificationsAsync(pieces, replaced, mustExist: true);
        }
        catch (QualificationClashException ex) when (ex.Clashes.FirstOrDefault(c => c.Wanted.Id == 0) is { Stored: { } taken } clash)
        {
            throw new RuleViolationException(Taken(machines.FirstOrDefault(m => m.MachineId == taken.MachineId)?.MachineName ?? taken.MachineId, taken, clash.By));
        }
    }

    private static string Taken(string machineName, StopQualification taken, string? by)
        => $"{machineName} a déjà un arrêt à ce moment : {When(taken.StopStart, taken.StopEnd)}, « {StopCauses.Label(taken.CauseCode)} »"
           + (by == null ? "" : $", donné par {by}") + ". Modifiez-le, ou corrigez les heures.";

    // What a declared panne writes, checked: times, team, and nothing already
    // counted at that time (replaced: the causes it takes the place of).
    private async Task<List<StopQualification>> PiecesAsync(Actor actor, IReadOnlyList<Machine> machines, ManualStop stop, QualForm form, QualBoard? board,
        IReadOnlyCollection<int> replaced)
    {
        var machine = machines.FirstOrDefault(m => m.MachineId == stop.MachineId)
                      ?? throw new RuleViolationException("Choisissez la ligne.");
        if (TimesError(stop) is { } error)
            throw new RuleViolationException(error);
        var (start, end) = Times(stop);
        var expected = Check(form, start);
        var may = await OwnAsync(actor);
        var pieces = new List<StopQualification>();
        for (var at = start; at < end;)
        {
            var poste = Postes.Of(at);
            var until = poste.Start.AddHours(8) < end ? poste.Start.AddHours(8) : end;
            var team = teams.GetTeamForShift(poste.ShiftDate, poste.ShiftId) is { Length: > 0 } t ? t : TeamScheduleService.NoTeam;
            // An account limited to its team declares the pannes of its own postes only (it would not see the others').
            if (!may(machine.MachineId, team))
                throw new RuleViolationException($"Le poste {Spiga.Core.Plant.Shifts.Label(poste.ShiftId)} du {poste.ShiftDate:dd/MM} est tenu par {team} : "
                                                 + "vous ne déclarez que les pannes des postes de votre équipe.");
            var q = new StopQualification
            {
                MachineId = machine.MachineId, StopStart = at, StopEnd = until, ShiftDate = poste.ShiftDate, ShiftId = poste.ShiftId,
                Team = team, IsManual = true,
            };
            Apply(q, form, expected);
            pieces.Add(q);
            at = until;
        }
        var (_, planning) = Repositories(actor, null);
        var taken = (await planning.GetQualificationsAsync(start.AddDays(-2), end))
            .FirstOrDefault(q => q.MachineId == machine.MachineId && !replaced.Contains(q.Id) && Overlap(q, start, end));
        if (taken != null)
            throw new RuleViolationException(Taken(machine.MachineName, taken, (await AuthorsAsync(planning, new[] { taken })).GetValueOrDefault(taken.Id)));
        if (board?.All.FirstOrDefault(r => r.MachineId == machine.MachineId && !r.IsManual && r.Start < end && r.End > start) is { } detected)
            throw new RuleViolationException($"Le compteur a vu un arrêt de {machine.MachineName} à ce moment : {When(detected.Start, detected.End)}. "
                                             + "Donnez-lui sa cause dans la liste, ou corrigez les heures.");
        return pieces;
    }

    private static string When(DateTime start, DateTime end) => $"le {start:dd/MM} de {start:HH:mm} à {end:HH:mm}";

    private static bool Overlap(StopQualification q, DateTime start, DateTime end) => q.StopStart < end && q.StopEnd > start;

    // Declared pannes join the board read before (no new read of the production database).
    public QualRow Add(QualBoard board, IReadOnlyList<StopQualification> pieces, string machineName)
    {
        var breaks = BreakSchedule.DayWindows(settings.PlannedBreaks);
        var rows = pieces.Select(q => RowOf(q, machineName, pieces, breaks)).ToList();
        board.All.AddRange(rows);
        return rows[0];
    }

    // The row of a cause without a detected stop. The pieces of one declared
    // panne (one per poste, end to start, same cause) share their RunStart, as
    // those of a detected stop.
    private static QualRow RowOf(StopQualification q, string machineName, IReadOnlyList<StopQualification> all, IReadOnlyList<(int Start, int End)> breaks)
    {
        var first = q;
        while (first.IsManual && Postes.Of(first.StopStart).Start == first.StopStart
               && all.FirstOrDefault(p => p.IsManual && p.MachineId == q.MachineId && p.StopEnd == first.StopStart && p.StopStart < first.StopStart
                                          && p.CauseCode == q.CauseCode) is { } before)
            first = before;
        return new QualRow
        {
            MachineId = q.MachineId, MachineName = machineName, Start = q.StopStart, End = q.StopEnd, RunStart = first.StopStart,
            ShiftDate = q.ShiftDate, ShiftId = q.ShiftId, Team = q.Team, Minutes = StopRules.NetMinutes(q, breaks), Qualification = q,
        };
    }

    // The cause taken off the whole stop (every poste it covers): left on
    // one poste, the next load would give it back to the others. For an
    // account limited to its team: off its team's postes.
    public async Task<int> RemoveAsync(Actor actor, ChangeAuthor author, QualBoard board, QualRow row, IReadOnlyList<QualificationClash>? replace = null)
    {
        actor.Demand(Permission);
        if (row.Qualification is not { Id: > 0 })
            return 0;
        FollowTeamNames(board);
        var may = await OwnAsync(actor);
        if (!may(row.MachineId, row.Team))
            throw new AccessDeniedException(NotYours(row));
        var whole = WithSiblings(board, row).Where(r => r.Qualification is { Id: > 0 }).ToList();
        var mine = whole.Where(r => may(r.MachineId, r.Team)).ToList();
        if (!row.IsManual && whole.Except(mine).Any(r => r.Start < row.Start))
            throw new RuleViolationException("Cet arrêt a commencé sur le poste d'une autre équipe, qui lui a donné cette cause. "
                                             + "Donnez-lui une autre cause au lieu de la retirer.");
        var (_, planning) = Repositories(actor, author);
        // A cause taken off stays off: the calendar does not give it back at
        // the next opening. A declared panne has no stop left to explain.
        var stops = mine.Where(r => !r.IsManual).ToList();
        var slots = stops.Count == 0 ? new() : await planning.GetEventsAsync(stops.Min(r => r.Start), stops.Max(r => r.End));
        var refused = stops.SelectMany(r => StopRules.Refusals(r.MachineId, r.Start, r.End, r.Qualification!.Comment, slots)).ToList();
        await planning.WriteQualificationsAsync(Array.Empty<StopQualification>(),
            mine.SelectMany(r => Known(r, replace, may) is var (known, others) ? others.Append(known) : others).OfType<StopQualification>().DistinctBy(q => q.Id).ToList(),
            refused: refused);
        foreach (var r in mine)
        {
            // A declared panne is only its cause: it leaves the list.
            if (r.IsManual)
                board.All.Remove(r);
            r.Qualification = null;
        }
        var removed = mine.Count;
        AppLogger.Log($"Cause retirée par {author.Login} : {row.MachineId} {row.Start:g} ({removed} poste(s))");
        return removed;
    }

    // The causes RemoveAsync would take off with this row, for « Annuler ».
    public static IReadOnlyList<(QualRow Row, StopQualification Cause)> CausesOf(QualBoard board, QualRow row)
        => WithSiblings(board, row).Where(r => r.Qualification is { Id: > 0 }).Select(r => (r, r.Qualification!)).ToList();

    // « Annuler » after RemoveAsync: the causes it took off, written again.
    public async Task RestoreAsync(Actor actor, ChangeAuthor author, QualBoard board, IReadOnlyList<(QualRow Row, StopQualification Cause)> removed,
        IReadOnlyList<QualificationClash>? replace = null)
    {
        actor.Demand(Permission);
        var may = await OwnAsync(actor);
        var (_, planning) = Repositories(actor, author);
        FollowTeamNames(board);
        foreach (var (row, q) in removed)
        {
            if (!teams.TeamNames.Contains(q.Team) && q.Team != TeamScheduleService.NoTeam)
                q.Team = row.Team = teams.GetTeamForShift(row.ShiftDate, row.ShiftId);
        }
        var back = removed.Where(x => x.Row.Qualification == null && may(x.Row.MachineId, x.Row.Team)).ToList();
        var ids = back.Select(x => x.Cause.Id).ToList();
        try
        {
            foreach (var (_, q) in back)
                q.Id = 0;
            // Given again meanwhile (by someone, or by the calendar): asked first.
            await planning.WriteQualificationsAsync(back.Select(x => x.Cause).ToList(),
                back.SelectMany(x => Shown(x.Cause, replace, may)).DistinctBy(q => q.Id).ToList());
        }
        catch
        {
            for (var i = 0; i < back.Count; i++)
                back[i].Cause.Id = ids[i];
            throw;
        }
        foreach (var (row, q) in back)
        {
            row.Qualification = q;
            if (!board.All.Contains(row))
                board.All.Add(row);
        }
    }

    // The causes now saved in place of this one, that the user was shown and
    // chose to replace. Refused when one is another team's.
    private static List<StopQualification> Shown(StopQualification wanted, IReadOnlyList<QualificationClash>? replace, Func<string, string, bool> may)
    {
        var shown = Clashes(wanted.MachineId, wanted.StopStart, wanted.Id, replace).Select(c => c.Stored).OfType<StopQualification>().ToList();
        if (shown.FirstOrDefault(q => !may(q.MachineId, q.Team)) is { } foreign)
            throw new AccessDeniedException($"La cause « {StopCauses.Label(foreign.CauseCode)} » est sur un poste de {foreign.Team} : vous ne pouvez pas la remplacer.");
        return shown;
    }

    private static IEnumerable<QualificationClash> Clashes(string machineId, DateTime start, int id, IReadOnlyList<QualificationClash>? replace)
        => replace?.Where(c => id != 0 && c.Wanted.Id == id || c.Wanted.MachineId == machineId && c.Wanted.StopStart == start) ?? Array.Empty<QualificationClash>();

    // The saved cause of a stop as the user knows it: read with the list, or
    // shown since in the window of the conflict. Others: more of them, shown
    // there too, that the new one takes the place of.
    private static (StopQualification? Cause, List<StopQualification> Others) Known(QualRow row, IReadOnlyList<QualificationClash>? replace, Func<string, string, bool> may)
    {
        if (!Clashes(row.MachineId, row.Start, row.Qualification?.Id ?? 0, replace).Any())
            return (row.Qualification, new());
        var shown = Shown(new StopQualification { MachineId = row.MachineId, StopStart = row.Start, Id = row.Qualification?.Id ?? 0 }, replace, may);
        // Changed in place when it is this stop's own; a panne declared over
        // it gives way to the detected stop.
        var same = shown.Where(q => q.IsManual == row.IsManual && Math.Abs((q.StopStart - row.Start).TotalMinutes) <= StopMatching.ToleranceMinutes)
            .MinBy(q => Math.Abs((q.StopStart - row.Start).TotalMinutes));
        return (same, shown.Where(q => q != same).ToList());
    }

    // Does one of these conflicts concern this stop (any of its postes)?
    public static bool Touches(QualBoard board, QualRow row, IReadOnlyList<QualificationClash> clashes)
        => WithSiblings(board, row).Any(r => Clashes(r.MachineId, r.Start, r.Qualification?.Id ?? 0, clashes).Any());

    // May the account replace all of these?
    public async Task<bool> MayReplaceAsync(Actor actor, IReadOnlyList<QualificationClash> clashes)
    {
        var may = await OwnAsync(actor);
        return clashes.All(c => c.Stored == null || may(c.Stored.MachineId, c.Stored.Team));
    }

    // What changed on these stops (every poste of each) between two reads of
    // the list: said to whoever is typing a cause for them, with its author.
    public async Task<IReadOnlyList<QualificationClash>> ChangedAsync(Actor actor, QualBoard before, QualBoard now, IReadOnlyList<QualRow> rows)
    {
        actor.Demand(Permission);
        var changed = new List<QualificationClash>();
        foreach (var row in rows.SelectMany(r => WithSiblings(before, r)).Distinct().Where(r => before.Sees(r.Team)))
        {
            var (old, read) = (row.Qualification, QualBoard.Find(now.All, row.MachineId, row.Start)?.Qualification);
            if (old == null ? read != null : read == null || !read.SaysTheSameAs(old))
                changed.Add(new QualificationClash(old ?? QualificationOf(row, null), read));
        }
        if (changed.Count == 0)
            return changed;
        var (_, planning) = Repositories(actor, null);
        var authors = await AuthorsAsync(planning, changed.Select(c => c.Stored ?? c.Wanted).ToList());
        return changed.Select(c => c with { By = authors.GetValueOrDefault((c.Stored ?? c.Wanted).Id) }).ToList();
    }

    private static async Task<Dictionary<int, string>> AuthorsAsync(PlanningRepository planning, IReadOnlyList<StopQualification> causes)
    {
        try
        {
            return (await planning.CauseAuthorsAsync(causes.Select(q => q.Id).ToList(), causes.Min(q => q.CreatedAt))).ToDictionary(a => a.Key, a => a.Value.Name);
        }
        catch (Exception ex)
        {
            AppLogger.Log("Auteur d'une cause illisible dans le journal : " + ex.Message);
            return new();
        }
    }

    // May this account write the causes of a line and a team? The right, the
    // machine and the team together, from one role: checked here for every
    // write, whatever the page showed.
    private async Task<Func<string, string, bool>> OwnAsync(Actor actor)
    {
        var (repository, _) = Repositories(actor, null);
        var sectors = (await repository.GetMachinesAsync()).ToDictionary(m => m.MachineId, m => m.Sector);
        return (machineId, team) => sectors.TryGetValue(machineId, out var sector) && actor.Allows(Permission, sector, machineId, team);
    }

    private static string NotYours(QualRow row)
        => $"L'arrêt de {row.MachineName} du {row.Start:dd/MM HH:mm} est sur un poste de {row.Team} : vous qualifiez les arrêts de votre équipe seulement.";

    // Same component failing again on the same line in 30 days: a preventive is due.
    public static string RepeatWarning(QualBoard board, string? machineId, string machineName, string? causeCode, string component, int currentId)
    {
        if (machineId == null || string.IsNullOrWhiteSpace(component) || StopCauses.Find(causeCode)?.Family != CauseFamily.Panne)
            return "";
        var previous = board.Recent30.Count(q => q.Id != currentId && q.MachineId == machineId && q.IsPanne
            && string.Equals(q.Component, component.Trim(), StringComparison.OrdinalIgnoreCase));
        return previous >= 2
            ? $"« {component.Trim()} » sur {machineName} : {previous + 1}e panne en 30 jours. Un préventif sur ce composant est conseillé."
            : "";
    }

    // Expected return: none without a date nor a time, 06:00 without a time,
    // today (when known) for a time alone.
    public static DateTime? ReadExpected(DateTime? date, string time, DateTime? today = null)
    {
        if (date == null && string.IsNullOrWhiteSpace(time) || (date ?? today) is not { } day)
            return null;
        if (string.IsNullOrWhiteSpace(time))
            return day.Date.AddHours(6);
        if (!TimeSpan.TryParse(time.Trim(), CultureInfo.InvariantCulture, out var t) || t < TimeSpan.Zero || t >= TimeSpan.FromDays(1))
            throw new RuleViolationException("Heure de retour prévue : format HH:mm (ex. 14:30).");
        return day.Date + t;
    }

    private DateTime? Check(QualForm form, DateTime stopStart)
    {
        if (StopCauses.Find(form.CauseCode) == null)
            throw new RuleViolationException("Choisissez une cause.");
        var expected = ReadExpected(form.ExpectedDate, form.ExpectedTime, Now);
        if (expected <= stopStart)
            throw new RuleViolationException($"Le retour prévu ({expected:dd/MM HH:mm}) est avant le début de l'arrêt ({stopStart:dd/MM HH:mm}) : corrigez sa date.");
        return expected;
    }

    private static void Apply(StopQualification q, QualForm form, DateTime? expected)
    {
        q.CauseCode = form.CauseCode!;
        q.Component = string.IsNullOrWhiteSpace(form.Component) ? null : form.Component.Trim();
        q.Technician = string.IsNullOrWhiteSpace(form.Technician) ? null : form.Technician.Trim();
        q.Comment = string.IsNullOrWhiteSpace(form.Comment) ? null : form.Comment.Trim();
        q.ExpectedEnd = expected;
    }

    private static StopQualification QualificationOf(QualRow row, StopQualification? known)
    {
        var q = known?.Copy() ?? new StopQualification
        {
            MachineId = row.MachineId, StopStart = row.Start, StopEnd = row.End, ShiftDate = row.ShiftDate, ShiftId = row.ShiftId, Team = row.Team, IsManual = row.IsManual,
        };
        // A stop still running when qualified: keep its latest end.
        if (!row.IsManual)
            q.StopEnd = known != null && known != row.Qualification && known.StopEnd > row.End ? known.StopEnd : row.End;
        return q;
    }

    // The row and the other postes of the same stop (every team's).
    private static IEnumerable<QualRow> WithSiblings(QualBoard board, QualRow row)
        => row.IsManual
            ? board.All.Where(r => r.MachineId == row.MachineId && r.RunStart == row.RunStart && r.IsManual).Append(row).Distinct()
            : board.All.Where(r => r.MachineId == row.MachineId && r.RunStart == row.RunStart && !r.IsManual).Append(row).Distinct();

    // What opening the page writes, and nothing else: the postes a long stop
    // ran into, the end of the stops qualified while going on, the causes of the
    // calendar. saved: every cause of these lines around the period.
    public static async Task<int> GiveAutomaticCausesAsync(PlanningRepository planning, List<QualRow> rows, List<StopQualification> saved, DateTime from, DateTime to, DateTime now)
    {
        // Not the reader's doing: the audit trail must not say so.
        planning.Author = AutoAuthor;
        await FollowLongStopsAsync(planning, rows, saved);
        return await QualifyFromCalendarAsync(planning, rows, saved, from, to, now);
    }

    // The same for the statistics, which show the saved causes and count the
    // stops without one: matched, each stop with its cause; saved, every
    // cause of these lines. Returns how many causes were given or made longer.
    public static async Task<int> FollowStopsAsync(PlanningRepository planning, IReadOnlyList<ProductionStop> stops,
        IReadOnlyDictionary<ProductionStop, StopQualification> matched, List<StopQualification> saved)
    {
        await AutoGate.WaitAsync();
        try
        {
            planning.Author = AutoAuthor;
            return await FollowLongStopsAsync(planning, stops.Select(s => RowOf(s, matched.GetValueOrDefault(s))).ToList(), saved);
        }
        finally
        {
            AutoGate.Release();
        }
    }

    private static QualRow RowOf(ProductionStop s, StopQualification? cause) => new()
    {
        MachineId = s.MachineId, MachineName = s.MachineName, Start = s.Start, End = s.End, RunStart = s.RunStart, SilentSince = s.SilentSince,
        ShiftDate = s.ShiftDate, ShiftId = s.ShiftId, Team = s.Team, Minutes = s.NetMinutes,
        IsNoData = s.IsMostlyNoData, IsLive = s.IsLive, Qualification = cause,
    };

    // A long stop qualified on one of its postes: the postes it ran into
    // since then get the same cause, and the ends follow (FollowEndsAsync).
    // A machine that writes nothing says neither: when it comes back, it may
    // have been producing all along (ReadEnd).
    private static async Task<int> FollowLongStopsAsync(PlanningRepository planning, List<QualRow> rows, List<StopQualification> saved)
    {
        var count = 0;
        foreach (var row in rows.Where(r => r.Qualification == null && r.ReadEnd > r.Start).OrderBy(r => r.Start).ToList())
        {
            var model = rows.Where(o => o.Qualification is { IsManual: false } && o.MachineId == row.MachineId && o.RunStart == row.RunStart && o.Start < row.Start)
                .MaxBy(o => o.Start)?.Qualification;
            if (model == null || !IsFree(saved, row))
                continue;
            var q = new StopQualification
            {
                MachineId = row.MachineId, StopStart = row.Start, StopEnd = row.ReadEnd, ShiftDate = row.ShiftDate, ShiftId = row.ShiftId,
                Team = row.Team, CauseCode = model.CauseCode, Component = model.Component, Technician = model.Technician,
                Comment = model.Comment, ExpectedEnd = model.ExpectedEnd,
            };
            if (await GiveAsync(planning, saved, row, q))
                count++;
        }
        return count + await FollowEndsAsync(planning, rows, saved);
    }

    // A cause given while the line was still stopped was saved with the end
    // known at that moment. It follows the stop: while it goes on, and once
    // to its real end, even if nobody looked in between (else the panne would
    // stay too short for good in the statistics). Nothing else is touched: a
    // cause given to a finished stop keeps the end saved with it, and no
    // cause may overlap another.
    private static async Task<int> FollowEndsAsync(PlanningRepository planning, List<QualRow> rows, List<StopQualification> saved)
    {
        var runs = rows.GroupBy(r => (r.MachineId, r.RunStart)).ToDictionary(g => g.Key, g => (Live: g.Any(r => r.IsLive), End: g.Max(r => r.End)));
        var count = 0;
        foreach (var row in rows.Where(r => r.Qualification is { IsManual: false }).ToList())
        {
            var q = row.Qualification!;
            var run = runs[(row.MachineId, row.RunStart)];
            // Given before the stop was over, or with the last reading as its end.
            if (!run.Live && q.CreatedAt > run.End && q.CreatedAt > q.StopEnd + OngoingStopService.LiveWindow)
                continue;
            var next = saved.Where(o => o != q && o.MachineId == q.MachineId && o.StopStart >= q.StopEnd).Select(o => o.StopStart).DefaultIfEmpty(DateTime.MaxValue).Min();
            var end = Min(row.ReadEnd, next);
            if (end <= q.StopEnd.AddMinutes(1))
                continue;
            var longer = q.Copy();
            longer.StopEnd = end;
            if (await GiveAsync(planning, saved, row, longer))
                count++;
        }
        return count;
    }

    // An automatic cause gives way: when somebody gave, changed or took off
    // this one a moment ago, theirs is shown and nothing is written.
    private static async Task<bool> GiveAsync(PlanningRepository planning, List<StopQualification> saved, QualRow row, StopQualification q)
    {
        var (given, now) = (true, (StopQualification?)q);
        try
        {
            await planning.SaveQualificationAsync(q);
        }
        catch (QualificationClashException ex)
        {
            (given, now) = (false, ex.Clashes[0].Stored);
        }
        saved.RemoveAll(o => o == row.Qualification || o.Id == now?.Id);
        if (now != null)
            saved.Add(now);
        row.Qualification = given || now is { IsManual: false } && Math.Abs((now.StopStart - row.Start).TotalMinutes) <= StopMatching.ToleranceMinutes ? now : null;
        return given;
    }

    private static bool IsFree(List<StopQualification> saved, QualRow row)
        => !saved.Any(q => q.MachineId == row.MachineId && Overlap(q, row.Start, row.End));

    // A detected stop lying in a planned stop or a maintenance of the
    // calendar (StopRules.SlotOf) gets its cause by itself, unless a person
    // took it off that slot (CalendarRefusal). One still running
    // shows the reason of its slot, and nothing is written, on none of its
    // postes, before it ends.
    private static async Task<int> QualifyFromCalendarAsync(PlanningRepository planning, List<QualRow> rows, List<StopQualification> saved,
        DateTime from, DateTime to, DateTime now)
    {
        var open = rows.Where(r => !r.HasCause && !r.IsManual).ToList();
        if (open.Count == 0)
            return 0;
        var slots = await planning.GetEventsAsync(from, to);
        var refused = await planning.GetRefusalsAsync(from, to);
        var running = rows.Where(r => r.IsLive).Select(r => (r.MachineId, r.RunStart)).ToHashSet();
        var count = 0;
        foreach (var row in open)
        {
            if (StopRules.SlotOf(row.MachineId, row.Start, row.End, row.IsLive, slots, now, refused) is not { } slot)
                continue;
            if (running.Contains((row.MachineId, row.RunStart)))
            {
                row.Slot = slot;
                continue;
            }
            if (!IsFree(saved, row))
                continue;
            var q = new StopQualification
            {
                MachineId = row.MachineId, StopStart = row.Start, StopEnd = row.End, ShiftDate = row.ShiftDate, ShiftId = row.ShiftId,
                Team = row.Team, CauseCode = slot.IsStop ? "NOPLAN" : "PREV", Technician = slot.Technician, Comment = AutoComment + slot.Task,
            };
            if (await GiveAsync(planning, saved, row, q))
                count++;
        }
        return count;
    }

    private static ChangeAuthor AutoAuthor => ChangeAuthor.Account(PlanningRepository.AutomaticLogin, "Suivi automatique des arrêts");

    private static DateTime Min(DateTime a, DateTime b) => a < b ? a : b;

    private (ProductionRepository Production, PlanningRepository Planning) Repositories(Actor actor, ChangeAuthor? author)
    {
        var (productionRepo, planning) = ScopedData.For(actor, Permission, production, appDb, settings);
        planning.Author = author ?? ChangeAuthor.Account(actor.Login, actor.DisplayName);
        return (productionRepo, planning);
    }
}

// Period (1, 7 or 30 days), one line or all, one team or all, without a cause only.
public sealed record QualFilter(int Days = 7, string? MachineId = null, string? Team = null, bool OnlyOpen = true);

public sealed record QualForm(string? CauseCode, string Component = "", string Technician = "", string Comment = "",
    DateTime? ExpectedDate = null, string ExpectedTime = "");

public sealed record ManualStop(string MachineId, DateTime Date, TimeSpan From, TimeSpan To, bool NextDay = false);

// One stop of the list: detected from the counter, or a panne declared by hand.
public sealed class QualRow
{
    public string MachineId { get; init; } = "";
    public string MachineName { get; init; } = "";
    public DateTime Start { get; init; }
    public DateTime End { get; init; }
    // Start of the whole stop: the rows of one long stop (one per poste / team) share it, and their cause.
    public DateTime RunStart { get; init; }
    public DateTime ShiftDate { get; init; }
    public int ShiftId { get; init; }
    public string Team { get; set; } = "";
    public double Minutes { get; init; }
    public bool IsNoData { get; init; }
    public bool IsLive { get; init; }
    // ProductionStop.SilentSince. ReadEnd: the last end the machine gave
    // (its start or before: nothing read at all).
    public DateTime? SilentSince { get; init; }
    public DateTime ReadEnd => SilentSince ?? End;
    public StopQualification? Qualification { get; set; }
    // Still running, in this slot of the Planification: explained, with no
    // cause saved yet.
    public MaintenanceEvent? Slot { get; set; }

    public string Key => $"{MachineId}|{Start:O}";
    public bool HasCause => Qualification != null;
    // « Sans cause »: neither a cause nor a planned slot.
    public bool NeedsCause => Qualification == null && Slot == null;
    public bool IsManual => Qualification?.IsManual == true;
    public bool IsAuto => Qualification?.Comment?.StartsWith(StopQualificationService.AutoComment, StringComparison.Ordinal) == true;
    public CauseFamily? Family => Qualification != null ? Qualification.Cause?.Family : Slot != null ? CauseFamily.Planifie : null;
    public string CauseLabel => Qualification == null && Slot != null
        // The words of the other screens (MachineStatus, OngoingStop).
        ? $"{MachineStatus.LabelOf(MachineRunState.Planned)} · {new OngoingStop { Slot = Slot }.CauseText}"
        : Qualification == null ? (IsNoData ? "Sans données" : "Sans cause")
        : StopCauses.Label(Qualification.CauseCode) + (string.IsNullOrEmpty(Qualification.Component) ? "" : " · " + Qualification.Component)
          + (IsAuto ? " · auto" : "");
}

public sealed class QualBoard
{
    public DateTime From { get; init; }
    public DateTime To { get; init; }
    public int Threshold { get; init; }
    public string? ProductionError { get; init; }
    // The teams whose stops the account may see; the others are only read to follow a long stop.
    public Func<string, bool> Sees { get; init; } = _ => true;
    // Every row read (all teams): siblings of a long stop.
    public List<QualRow> All { get; init; } = new();
    public List<ProductionStop> Micro { get; init; } = new();
    public List<StopQualification> Recent30 { get; init; } = new();
    public List<string> Components { get; init; } = new();
    public List<string> Technicians { get; init; } = new();

    // The stop shown under this line and start: the same one read again (its
    // start can move by a reading, StopMatching) or none, never another.
    public static QualRow? Find(IEnumerable<QualRow> rows, string? machineId, DateTime start)
    {
        if (string.IsNullOrEmpty(machineId) || start.Year < 2000)
            return null; // a link typed or cut by hand
        var (_, _, poste) = Postes.Of(start);
        return rows.Where(r => r.MachineId == machineId && Postes.Of(r.Start).Start == poste
                               && Math.Abs((r.Start - start).TotalMinutes) <= StopMatching.ToleranceMinutes)
            .MinBy(r => Math.Abs((r.Start - start).TotalMinutes));
    }

    // What the page shows for a team (null = all) and the "sans cause" box:
    // computed again after each save, without reading the databases.
    public QualView View(string? team, bool onlyOpen)
    {
        var mine = All.Where(r => Sees(r.Team) && (team == null || r.Team == team)).ToList();
        var micro = Micro.Where(s => Sees(s.Team) && (team == null || s.Team == team)).ToList();
        var detected = mine.Where(r => !r.IsManual && !r.IsLive).ToList();
        var open = mine.Where(r => r.NeedsCause).ToList();
        return new QualView(
            mine.Where(r => !onlyOpen || r.NeedsCause).OrderByDescending(r => r.Start).ToList(),
            mine.Where(r => r.HasCause).OrderByDescending(r => r.Qualification!.CreatedAt).Take(8).ToList(),
            open.Count, open.Sum(r => r.Minutes),
            detected.Count == 0 ? 100 : Math.Round(100.0 * detected.Count(r => !r.NeedsCause) / detected.Count),
            mine.Count(r => r.IsAuto), micro.Count, micro.Sum(s => s.NetMinutes));
    }
}

public sealed record QualView(List<QualRow> Rows, List<QualRow> Recent, int OpenCount, double OpenMinutes, double Rate,
    int AutoCount, int MicroCount, double MicroMinutes);
