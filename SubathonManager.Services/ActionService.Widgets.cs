using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using SubathonManager.Core.Enums;
using SubathonManager.Core.Events;
using SubathonManager.Core.Models;
using SubathonManager.Core.Objects;
using SubathonManager.Data;
using SubathonManager.Data.Widgets;

namespace SubathonManager.Services;

public partial class ActionService {
    private const int MaxWidgetKeyLength = 128;

    private async Task<bool> RunAddWidgetAsync(ActionStep step, ActionStep original, ActionRunProgress progress) {
        await WidgetCatalog.LoadIndexAsync(factory);

        WidgetCatalogEntry? entry = WidgetCatalog.EntriesForPackId(step.Target.Trim())
            .MaxBy(e => e.Version, Comparer<string>.Create(WidgetPackPaths.CompareVersions));

        WidgetPackInstaller.InstalledPack? pack = entry == null
            ? null
            : WidgetPackInstaller.MountInPlace(WidgetCatalog.ToAbsolutePath(entry.PackPath));

        if (pack == null || WidgetTypeHelper.DetectFromPath(pack.HtmlPath) != WidgetType.Html) {
            logger?.LogError("[Actions] Add Widget: \"{Widget}\" is not an installed widget",
                step.TargetName ?? step.Target);
            return false;
        }

        await using AppDbContext db = await factory.CreateDbContextAsync();
        Route? route = await FindRouteAsync(db, step);

        if (route == null) {
            logger?.LogError("[Actions] Add Widget: overlay \"{Overlay}\" does not exist",
                step.ScopeName ?? step.Scope);
            return false;
        }

        string key = string.IsNullOrWhiteSpace(step.Key) ? Widget.NewActionKey() : step.Key.Trim();

        if (key.Length > MaxWidgetKeyLength) {
            logger?.LogError("[Actions] Add Widget: key \"{Key}\" is over {Max} characters", key,
                MaxWidgetKeyLength);
            return false;
        }

        if (await db.Widgets.AnyAsync(w => w.ActionKey == key)) {
            logger?.LogError("[Actions] Add Widget: key \"{Key}\" is already used by another widget", key);
            return false;
        }

        int top = await db.Widgets.Where(w => w.RouteId == route.Id).MaxAsync(w => (int?)w.Z) ?? 0;
        WidgetPackManifest manifest = pack.Manifest;

        var widget = new Widget(manifest.Name, pack.HtmlPath) {
            Type = WidgetType.Html, RouteId = route.Id, ActionKey = key, Z = top + 1,
            ScaleX = manifest.ScaleX > 0 ? manifest.ScaleX : 1f,
            ScaleY = manifest.ScaleY > 0 ? manifest.ScaleY : 1f
        };

        var helper = new WidgetEntityHelper(factory, logger ?? (ILogger)NullLogger.Instance);
        WidgetMeta metadata = await helper.AddHtmlWidgetAsync(db, widget);

        if (metadata.Globals is { Vars.Count: > 0 } wanted)
            await EnsureTypedGlobalsAsync(wanted.Vars, $"Widget \"{widget.Name}\"");

        ApplyWidgetProperties(widget, step, original);
        await db.SaveChangesAsync();

        if (!string.IsNullOrEmpty(step.OutputVariable)) progress.SetVariable(step.OutputVariable, key);
        OverlayEvents.RaiseWidgetUpserted(widget, true);
        return true;
    }

    private async Task<bool> RunModifyWidgetAsync(ActionStep step, ActionStep original) {
        string key = step.Key?.Trim() ?? "";
        await using AppDbContext db = await factory.CreateDbContextAsync();
        Widget? widget = await db.Widgets.Include(w => w.CssVariables).Include(w => w.JsVariables)
            .FirstOrDefaultAsync(w => w.ActionKey == key);

        if (widget == null) {
            logger?.LogError("[Actions] Modify Widget: no widget has the key \"{Key}\"", key);
            return false;
        }

        await WidgetCatalog.LoadIndexAsync(factory);
        string? packId = PackIdOf(widget);

        if (!step.Target.Trim().Equals(packId, StringComparison.OrdinalIgnoreCase)) {
            logger?.LogError("[Actions] Modify Widget: \"{Key}\" is {Actual}, not {Expected}", key,
                packId ?? "not an installed widget", step.TargetName ?? step.Target);
            return false;
        }

        bool wasVisible = widget.Visibility;
        (bool changed, bool css, bool js) = ApplyWidgetProperties(widget, step, original);

        await db.SaveChangesAsync();

        if (changed) OverlayEvents.RaiseWidgetUpserted(widget, js || (widget.Visibility && !wasVisible));
        if (css && widget.Visibility) OverlayEvents.RaiseWidgetVarsUpdated(widget.Id, widget.CssVariables, []);
        return true;
    }

    private async Task<bool> RunRemoveWidgetAsync(ActionStep step) {
        string key = step.Key?.Trim() ?? "";
        await using AppDbContext db = await factory.CreateDbContextAsync();
        Widget? widget = await db.Widgets.FirstOrDefaultAsync(w => w.ActionKey == key);

        if (widget == null) {
            logger?.LogWarning("[Actions] Remove Widget: no widget has the key \"{Key}\"", key);
            return true;
        }

        await RemoveWidgetsAsync(db, [widget]);
        return true;
    }

    private async Task<bool> RunRemoveActionWidgetsAsync(ActionStep step) {
        var packs = new HashSet<string>(step.Widgets ?? [], StringComparer.OrdinalIgnoreCase);
        List<Guid> overlays = (step.Overlays ?? []).Select(o => Guid.TryParse(o, out Guid id) ? id : Guid.Empty)
            .ToList();

        await using AppDbContext db = await factory.CreateDbContextAsync();
        List<Widget> found = await db.Widgets
            .Where(w => w.ActionKey != null && (overlays.Count == 0 || overlays.Contains(w.RouteId)))
            .ToListAsync();

        if (packs.Count > 0) {
            await WidgetCatalog.LoadIndexAsync(factory);
            found = found.Where(w => PackIdOf(w) is { } packId && packs.Contains(packId)).ToList();
        }

        await RemoveWidgetsAsync(db, found);
        logger?.LogInformation("[Actions] Removed {Count} action widget(s)", found.Count);
        return true;
    }

    private static string? PackIdOf(Widget widget) {
        return WidgetCatalog.EntryForWidget(widget.HtmlPath)?.PackId;
    }

    public static async Task RemoveWidgetsAsync(AppDbContext db, List<Widget> widgets) {
        if (widgets.Count == 0) return;

        db.Widgets.RemoveRange(widgets);
        await db.SaveChangesAsync();
        foreach (Widget widget in widgets) OverlayEvents.RaiseWidgetRemoved(widget.RouteId, widget.Id);
    }

    private static async Task<Route?> FindRouteAsync(AppDbContext db, ActionStep step) {
        string scope = step.Scope?.Trim() ?? "";
        if (Guid.TryParse(scope, out Guid id) && await db.Routes.FirstOrDefaultAsync(r => r.Id == id) is { } route)
            return route;

        string name = (step.ScopeName ?? scope).Trim();
        List<Route> routes = await db.Routes.AsNoTracking().ToListAsync();
        return routes.FirstOrDefault(r => r.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
    }

    private (bool Changed, bool Css, bool Js) ApplyWidgetProperties(Widget widget, ActionStep step,
        ActionStep original) {
        var changed = false;
        var css = false;
        var js = false;

        HashSet<string> fromVariables = original.BodyArguments()
            .Where(a => ActionStepTypeHelper.FindTokens(a.Value).Any())
            .Select(a => a.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

        foreach ((string name, string value) in step.BodyArguments()) {
            if (value.Length == 0 && fromVariables.Contains(name)) continue;

            if (widget.SetActionProperty(name, value) is { } error) {
                logger?.LogError("[Actions] {Step} \"{Key}\": {Error}", step.Type.GetLabel(), widget.ActionKey,
                    error);
                continue;
            }

            changed = true;
            css |= name.StartsWith("css.", StringComparison.OrdinalIgnoreCase);
            js |= name.StartsWith("js.", StringComparison.OrdinalIgnoreCase);
        }

        return (changed, css, js);
    }
}
