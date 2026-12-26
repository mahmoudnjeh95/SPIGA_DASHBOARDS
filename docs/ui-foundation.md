# Building a screen: the shared pieces

How a page of `src/Spiga.UI` uses what every page shares. Two pages use all of
it and serve as models: `Pages/Overview.razor` and `Pages/Conditionnement.razor`.

A page starts with `@inherits SpigaPage`. It then has `Session`, `Actor`,
`Now`, `Nav`, `Error`, `Info`, `Dirty`, and the methods below.

| I want to... | Use |
| --- | --- |
| Read the data of the page | `Load(...)` |
| Save something, say it worked | `Run(..., "Enregistré.")` |
| Ask before deleting | `ConfirmAsync(title, impact)` |
| Offer « Annuler » after an action | `Done(message, undo)` |
| Protect what is typed | `Dirty = true` |
| Open a window | `<Dialog>` |
| Refresh by itself | `<AutoRefresh>` and `Refresh(...)` |
| Say how old the figures are | `<DataAge>` |
| Show the state of a machine | `<MachineStateTag>` and `MachineStatus` |
| Write a figure with its unit | `Fmt` |
| Turn days into times | `Period` |

## Messages and errors

```razor
<Flash Error="@Error" />

@code {
    protected override Task OnInitializedAsync() => Load(ReadAsync);

    private async Task ReadAsync() => _rows = await Service.ListAsync(Actor);

    private async Task SaveAsync()
    {
        if (await Run(() => Service.SaveAsync(Actor, _draft), "Rôle enregistré."))
        {
            Dirty = false;
            await Load(ReadAsync);   // the message stays on screen
        }
    }
}
```

- Success and errors are shown over the page (bottom right; bottom of the
  screen on a phone), wherever it is scrolled, and announced to screen
  readers. They stay when the page reads its data again.
- `<Flash>` also keeps the **error** in the page, with « Réessayer » when it
  was a read. It no longer shows `Info`.
- `Load` = `Run` for reading. If the database does not answer, the page says
  so, offers « Réessayer » and tries again by itself every 30 s.
- `Run` with a success text is a **write**: on failure it says that nothing was
  saved and offers no automatic retry (it could write twice).
- `Run` catches every exception except cancellation. Do not add a
  `try/catch` around it to show a message.
- `Run` does nothing once signed out, and waits while the session is locked.
- An exception in a click handler becomes a message. One in the rendering
  shows a card with « Réessayer » (`PageBoundary`). The connection survives.

## Asking first, and undoing

```csharp
if (!await ConfirmAsync($"Supprimer le rôle « {role.Name} » ?", $"Il est donné à {Plural.Of(n, "compte")}."))
    return;
if (await Run(() => Service.DeleteAsync(Actor, role.Id)))
    Done("Rôle supprimé.", undo: () => Run(() => Service.RestoreAsync(Actor, role.Id), "Rôle rétabli."));
```

The title names the object, the second text says what changes. Other button
than « Supprimer »: `yes: "Remplacer"`. Not dangerous: `danger: false`.

Use `Done` with an undo only when the action can really be taken back.

## Unsaved changes

Set `Dirty = true` when something is typed, `false` once saved or given up:

```razor
<input @bind="_name" @bind:after="() => Dirty = true" />
```

The menu, links, Back and « Se déconnecter » then ask « Modifications non
enregistrées »; closing or reloading the tab asks in the browser's words.
Nothing else to write. Changing what is edited *inside* the page (another role,
another day) is up to the page: `if (!await ConfirmLeaveAsync()) return;`.

A change of `?query` on the same page does not ask.

## Windows

```razor
<Dialog Open="_edit != null" Title="Absence de Mohamed Ali" OnClose="() => _edit = null" CloseOnBackdrop="!Dirty">
    <ChildContent>...</ChildContent>
    <Actions>
        <button type="button" class="bar" @onclick="() => _edit = null">Annuler</button>
        <button type="button" class="bar acc" @onclick="SaveAsync">Enregistrer</button>
    </Actions>
</Dialog>
```

`Size`: `"small"`, `""` or `"large"`. The rest of the page cannot be reached,
Escape calls `OnClose`, the focus starts on the first field (or on the element
marked `autofocus`) and goes back where it was. On a phone it is a sheet at the
bottom of the screen.

## Tables

- `GridTable` for a table with sorting and filters; else
  `<div class="scroll"><table class="t">...</table></div>`. **Always** put the
  table in one of the two: wider than its card, it scrolls inside it.
- Nothing to do for the titles: they stick when the table fits, and stay with
  the table when it scrolls sideways.
- `GridTable` publishes the filtered rows (`ShownChanged`) again when `Items`
  changes: an export of these rows is always what is on screen.
- A clickable row outside `GridTable`: `<tr class="clickable" tabindex="0" @onclick="...">`.
  Enter and Space then work. For another element add `data-sp-click`.

## Machines, and the age of the data

```razor
<DataAge Last="_lastData" Now="Now" />
<AutoRefresh At="_readAt" OnRefresh="() => Refresh(ReadAsync)" Paused="@(!_isLive)" />
<MachineStateTag Status="MachineStatus.Of(state, stop)" Now="Now" />
```

- `MachineStatus.Of(state, stop)`: `state` from `PlantData.StateAsync`, `stop`
  from `PlantData.OngoingStopsAsync` (null: none). Four states only: « En
  marche », « À l'arrêt », « Arrêt planifié », « Sans données ». A planned stop
  is never red and never listed as a fault. `MachineStatus.Summary(...)` counts
  them.
- `AutoRefresh` reads every 60 s, not while locked, hidden or `Paused`.
  `Refresh` is quiet: when it fails the figures stay, with « Actualisation
  impossible, chiffres de 14:32 ». Set `_readAt = Now` after each read. Throw in
  the read if the service reports the failure in its result (see
  `Overview.ReadAsync`).
- Do not auto-refresh a form.

## Figures

`Fmt.Pct`, `TargetPct` (a target as typed), `SharePct` (waste, often under 1 %),
`Mass` (total), `Kg`, `KgExact` (an entry, to the gram), `Grams`, `Factors`
(D · P · Q). They put a no-break space before the unit: in a test, expect
`"78,4\u00A0%"`.

## Production days

A production day runs from 06:00 to 06:00. `Period.Days(now)` gives the days,
`Period.Range(now)` the times, `Period.RangeOf(first, last)` the times of two
dates. `Period.DayRule` is the text to show under a total. `PeriodPicker` takes
the choices in `Kinds`; add `PeriodKind.LastMonth` for payroll.

## Colours and sizes

Use the tokens at the top of `spiga.css`, never a colour of your own for text.

| Token | For |
| --- | --- |
| `--fg`, `--fg2`, `--fg3` | text, from strong to discreet (all readable) |
| `--accent-fg` | blue **text** (`--accent` is for borders and shapes) |
| `--accent-fill`, `--ok-fill`, `--bad-fill` | a background under **white** text |
| `--ok`, `--warn`, `--bad` and their `-soft` | text on its soft background |

`class="savebar"` keeps the buttons of a form at the bottom of the screen,
phones included. Buttons and fields grow to 44 px on touch screens. Below
1024 px the menu is a drawer. `class="nowrap"` keeps a cell on one line.

## The inactivity lock

One minute before the lock, a window offers to stay. Once locked, the page
leaves the document of the browser; the server keeps it, so what was typed comes
back with the password. Reads, writes and clicks are refused meanwhile. Another
person signing in starts from a new page: `UiState`, messages and unsaved
changes are cleared.

So a page must:

- go through `Run`, `Load` or `Refresh` for its data (they know about the lock);
- keep filters that survive navigation in `UiState`, and clear any new property
  in `UiState.Reset()` (a test fails otherwise);
- never keep a person's data in a `static` or in the browser's storage.
