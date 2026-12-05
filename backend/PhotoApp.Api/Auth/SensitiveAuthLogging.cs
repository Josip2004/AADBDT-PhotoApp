using System.Data.Common;
using System.Text;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace PhotoApp.Api.Auth;

// Keeps sign-in secrets (authorization codes, OAuth state, correlation and external cookies, provider error texts and
// answers) out of every log sink, whatever log levels are configured.
//
// The application's ILoggerFactory is wrapped once, so every logger and every provider (console, debug, EventSource,
// EventLog, anything added later) receives only the sanitised entries. Configuration can raise or lower levels, but it
// cannot turn this off: the rules are code, applied before an entry reaches the providers. Three rules:
//
//   1. Authentication handlers (categories Microsoft.AspNetCore.Authentication.*: Google, OAuth, cookie and bearer
//      handlers). Their messages can contain the authorization URL with the state, Set-Cookie values and the
//      provider's error description. Every entry is replaced by its event name and id and the scheme name; its
//      structured values, its exception and its scopes are dropped (the exception's type names are kept).
//   2. Any entry with a QueryString value (the request logs of Microsoft.AspNetCore.Hosting.Diagnostics, whose query
//      holds code and state on a provider callback): the message is rebuilt without the query string, and the value
//      is removed from the structured values. Method, path, status and duration remain.
//   3. While an external sign-in request is handled (path /api/auth/external...), an entry that carries an exception
//      is replaced completely: messages of exceptions and inner exceptions (Identity, Npgsql, EF Core, HTTP handlers)
//      can contain request data, and some entries copy the exception text into their own message (EF Core's
//      SaveChangesFailed does). Only the category, event id and name, level, exception types, database error codes
//      (SqlState) and the stack trace are written; the original message, structured values, exception object and
//      formatter are not passed on.
//
// This is not a filter for token formats: whole messages are replaced by fixed safe text, so it does not depend on
// what a secret looks like. Outside the application's logging pipeline (a reverse proxy's access log, browser
// history, DiagnosticListener subscribers) nothing is protected by this class.
public static class SensitiveAuthLogging
{
    private const string AuthenticationCategoryPrefix = "Microsoft.AspNetCore.Authentication";

    public static IServiceCollection AddSensitiveAuthLogProtection(this IServiceCollection services)
    {
        services.AddLogging();
        services.AddHttpContextAccessor();
        services.Replace(ServiceDescriptor.Singleton<ILoggerFactory>(provider => new ProtectedLoggerFactory(
            new LoggerFactory(
                provider.GetServices<ILoggerProvider>(),
                provider.GetRequiredService<IOptionsMonitor<LoggerFilterOptions>>(),
                provider.GetService<IOptions<LoggerFactoryOptions>>(),
                provider.GetService<IExternalScopeProvider>()),
            provider.GetRequiredService<IHttpContextAccessor>())));
        return services;
    }

    // Types (outer to inner), database error codes and the stack trace of the innermost exception; never a message.
    public static string DescribeException(Exception exception)
    {
        var text = new StringBuilder("Exception (messages removed): ");
        var innermost = exception;

        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current != exception)
            {
                text.Append(" <- ");
            }

            text.Append(current.GetType().FullName);

            if (current is DbException { SqlState: { Length: > 0 } sqlState })
            {
                text.Append(" (SqlState ").Append(sqlState).Append(')');
            }

            innermost = current;
        }

        if (innermost.StackTrace is { } stackTrace)
        {
            text.Append(Environment.NewLine).Append(stackTrace);
        }

        return text.ToString();
    }

    private sealed class ProtectedLoggerFactory(ILoggerFactory inner, IHttpContextAccessor accessor) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) =>
            new ProtectedLogger(inner.CreateLogger(categoryName), categoryName, categoryName.StartsWith(AuthenticationCategoryPrefix, StringComparison.Ordinal), accessor);

        public void AddProvider(ILoggerProvider provider) => inner.AddProvider(provider);

        public void Dispose() => inner.Dispose();
    }

    private sealed class ProtectedLogger(ILogger inner, string category, bool authenticationHandler, IHttpContextAccessor accessor) : ILogger
    {
        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull =>
            authenticationHandler ? null : inner.BeginScope(state);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!inner.IsEnabled(logLevel))
            {
                return;
            }

            var values = state as IReadOnlyList<KeyValuePair<string, object?>>;

            // Rule 1: only fixed text for authentication handlers.
            if (authenticationHandler)
            {
                var scheme = values?.FirstOrDefault(pair => pair.Key == "AuthenticationScheme").Value as string;
                var message = $"Authentication event {eventId.Name ?? "unnamed"} ({eventId.Id})"
                    + (scheme is null ? "" : $", scheme {scheme}")
                    + "; details removed because they can contain sign-in data."
                    + (exception is null ? "" : $" Exception types: {ExceptionTypes(exception)}.");
                inner.Log(logLevel, eventId, new SafeEntry(message, scheme is null ? [] : [new("AuthenticationScheme", scheme)]), null, SafeEntry.Format);
                return;
            }

            // Rule 3: during an external sign-in request, an entry with an exception is replaced by safe facts only.
            if (exception is not null && IsExternalSignInRequest())
            {
                var safe = $"{category}: event {eventId.Name ?? "unnamed"} ({eventId.Id}) at level {logLevel}; "
                    + "message removed because the entry carries an exception, which can contain request data. "
                    + DescribeException(exception);
                inner.Log(logLevel, eventId, new SafeEntry(safe, []), null, SafeEntry.Format);
                return;
            }

            // Rule 2: no query strings.
            if (values is not null && values.Any(pair => pair.Key == "QueryString" && pair.Value?.ToString() is { Length: > 0 }))
            {
                var kept = values.Where(pair => pair.Key != "QueryString" && pair.Key != "{OriginalFormat}").ToList();
                inner.Log(logLevel, eventId, new SafeEntry(WithoutQuery(values, eventId), kept), exception, (entry, _) => entry.ToString());
                return;
            }

            inner.Log(logLevel, eventId, state, exception, formatter);
        }

        private bool IsExternalSignInRequest() =>
            accessor.HttpContext?.Request.Path.StartsWithSegments(AuthenticationSetup.ExternalPathPrefix, StringComparison.OrdinalIgnoreCase) == true;

        // The entry's own message template without {QueryString}, filled with its values.
        private static string WithoutQuery(IReadOnlyList<KeyValuePair<string, object?>> values, EventId eventId)
        {
            if (values.FirstOrDefault(pair => pair.Key == "{OriginalFormat}").Value is not string template)
            {
                return $"{eventId.Name ?? "Request"} (query string removed): "
                    + string.Join(", ", values.Where(pair => pair.Key != "QueryString").Select(pair => $"{pair.Key}={pair.Value}"));
            }

            var text = template.Replace("{QueryString}", "", StringComparison.Ordinal);

            foreach (var (key, value) in values)
            {
                if (key != "QueryString" && key != "{OriginalFormat}")
                {
                    text = text.Replace("{" + key + "}", value?.ToString() ?? "-", StringComparison.Ordinal);
                }
            }

            return text + " (query string removed)";
        }

        private static string ExceptionTypes(Exception exception)
        {
            var types = new List<string>();

            for (var current = exception; current is not null; current = current.InnerException)
            {
                types.Add(current.GetType().FullName ?? current.GetType().Name);
            }

            return string.Join(" <- ", types);
        }
    }

    // A log entry made only of safe text and safe structured values.
    private sealed class SafeEntry(string message, IReadOnlyList<KeyValuePair<string, object?>> values) : IReadOnlyList<KeyValuePair<string, object?>>
    {
        public static readonly Func<SafeEntry, Exception?, string> Format = (entry, _) => entry.ToString();

        public KeyValuePair<string, object?> this[int index] => values[index];

        public int Count => values.Count;

        public IEnumerator<KeyValuePair<string, object?>> GetEnumerator() => values.GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        public override string ToString() => message;
    }
}
