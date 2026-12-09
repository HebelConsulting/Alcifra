// Client diagnostics on the web (#2684, ADR 1146): what the browser ALONE can see — a script error, an unhandled
// promise rejection, a console.error — buffered here, plus the page's visibility/focus signals that pace the
// workbench reporter's rounds, and the user agent it records as the client's OS. Nothing is sent from this file: the
// .NET reporter decides whether and what, exactly as on the phone and the desktop.
//
// Errors before Blazor has attached are KEPT and drained on attach — the first page's script failure is the one a
// report most often needs, and it happens before any .NET code is listening.
window.alcifraDiagnostics = (function () {
    var dotnet = null;
    var pending = [];
    var visible = document.visibilityState === 'visible';

    function push(entry) {
        if (dotnet) {
            dotnet.invokeMethodAsync('OnBrowserEntry', entry.level, entry.category, entry.message, entry.exception);
        } else {
            pending.push(entry);
            if (pending.length > 200) { pending.splice(0, pending.length - 200); }
        }
    }

    function text(value) {
        if (!value) { return null; }
        return value.stack ? String(value.stack) : String(value);
    }

    window.addEventListener('error', function (e) {
        push({ level: 4, category: 'browser', message: e.message || 'A script error', exception: text(e.error) });
    });
    window.addEventListener('unhandledrejection', function (e) {
        push({ level: 4, category: 'browser', message: 'An unhandled promise rejection', exception: text(e.reason) });
    });
    var originalError = console.error ? console.error.bind(console) : function () {};
    console.error = function () {
        try {
            var parts = Array.prototype.map.call(arguments, function (a) { return text(a) || String(a); });
            push({ level: 4, category: 'console', message: parts.join(' '), exception: null });
        } catch (ignored) { }
        return originalError.apply(null, arguments);
    };

    function setVisible(value) {
        visible = value;
        if (dotnet) { dotnet.invokeMethodAsync('OnVisibilityChanged', visible); }
    }
    document.addEventListener('visibilitychange', function () { setVisible(document.visibilityState === 'visible'); });
    window.addEventListener('focus', function () { setVisible(true); });
    window.addEventListener('blur', function () { /* visibilitychange carries the truth; blur alone hides nothing */ });

    return {
        // Blazor attaches its callback; whatever the first page buffered is handed over now.
        attach: function (ref) {
            dotnet = ref;
            for (var i = 0; i < pending.length; i++) {
                dotnet.invokeMethodAsync('OnBrowserEntry', pending[i].level, pending[i].category, pending[i].message, pending[i].exception);
            }
            pending = [];
        },
        userAgent: function () { return navigator.userAgent; },
        isVisible: function () { return visible; }
    };
})();
