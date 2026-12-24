using System.Diagnostics.CodeAnalysis;
using SubathonManager.Core.Models;

namespace SubathonManager.Core.Events;

[ExcludeFromCodeCoverage]
public static class OverlayEvents {
    public static event Action<Guid>? OverlayRefreshRequested;
    public static event Action<Guid, float, float, int, int, float, float>? WidgetRefreshRequested;
    public static event Action<Guid, IEnumerable<CssVariable>, IEnumerable<JsVariable>>? WidgetVarsUpdated;
    public static event Action<Widget, bool>? WidgetUpserted;
    public static event Action<Guid, Guid>? WidgetRemoved;

    public static void RaiseWidgetUpserted(Widget widget, bool reload) {
        WidgetUpserted?.Invoke(widget, reload);
    }

    public static void RaiseWidgetRemoved(Guid routeId, Guid widgetId) {
        WidgetRemoved?.Invoke(routeId, widgetId);
    }

    public static void RaiseOverlayRefreshRequested(Guid routeGuid) {
        OverlayRefreshRequested?.Invoke(routeGuid);
    }

    public static void RaiseOverlayRefreshAllRequested() {
        OverlayRefreshRequested?.Invoke(Guid.Empty);
    }

    public static void RaiseWidgetVarsUpdated(Guid widgetId,
        IEnumerable<CssVariable> cssVars, IEnumerable<JsVariable> jsVars) {
        WidgetVarsUpdated?.Invoke(widgetId, cssVars, jsVars);
    }

    public static void RaiseWidgetRefreshRequested(Guid widgetId, float x, float y, int width, int height, float scaleX,
        float scaleY) {
        WidgetRefreshRequested?.Invoke(widgetId, x, y, width, height, scaleX, scaleY);
    }
}