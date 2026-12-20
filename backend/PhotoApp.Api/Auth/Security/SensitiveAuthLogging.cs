using System.Data.Common;
using System.Text;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;

namespace PhotoApp.Api.Auth;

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

            if (exception is not null && IsExternalSignInRequest())
            {
                var safe = $"{category}: event {eventId.Name ?? "unnamed"} ({eventId.Id}) at level {logLevel}; "
                    + "message removed because the entry carries an exception, which can contain request data. "
                    + DescribeException(exception);
                inner.Log(logLevel, eventId, new SafeEntry(safe, []), null, SafeEntry.Format);
                return;
            }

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
