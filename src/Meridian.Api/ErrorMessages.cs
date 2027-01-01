using System.Globalization;

internal static class ErrorMessages
{
    public static string Normalize(string? language) =>
        language?.Trim().ToLowerInvariant() is "uk" ? "uk" :
        language?.Trim().ToLowerInvariant() is "ru" ? "ru" : "en";

    public static string AcceptLanguage(string header)
    {
        var best = "en";
        var bestQuality = 0.0;
        foreach (var item in header.Split(','))
        {
            var parts = item.Split(';', StringSplitOptions.TrimEntries);
            var language = parts[0].Trim().Split('-')[0].ToLowerInvariant();
            if (language is not ("en" or "uk" or "ru")) continue;
            var quality = 1.0;
            foreach (var part in parts.Skip(1))
                if (part.StartsWith("q=", StringComparison.OrdinalIgnoreCase) &&
                    (!double.TryParse(part.AsSpan(2), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out quality) ||
                     quality is < 0 or > 1))
                    quality = 0;
            if (quality > bestQuality) { best = language; bestQuality = quality; }
        }
        return best;
    }

    public static string Get(string key, string language) => (key, language) switch
    {
        ("question", "uk") => "Запитання має містити від 1 до 2000 символів.",
        ("question", "ru") => "Вопрос должен содержать от 1 до 2000 символов.",
        ("question", _) => "Question must contain 1 to 2000 characters.",
        ("parameters", "uk") => "Недопустимий сайт, напрямок, мова або країна.",
        ("parameters", "ru") => "Недопустимый сайт, направление, язык или страна.",
        ("parameters", _) => "Invalid site, target, language, or country.",
        ("law_bad_request", "uk") => "Юридичний сервіс відхилив запит.",
        ("law_bad_request", "ru") => "Юридический сервис отклонил запрос.",
        ("law_bad_request", _) => "The legal service rejected the request.",
        ("unavailable", "uk") => "Юридичний сервіс недоступний.",
        ("unavailable", "ru") => "Юридический сервис недоступен.",
        ("unavailable", _) => "The legal service is unavailable.",
        ("timeout", "uk") => "Час очікування відповіді сервісу вичерпано.",
        ("timeout", "ru") => "Время ожидания ответа сервиса истекло.",
        ("timeout", _) => "Upstream request timed out.",
        (_, "uk") => "Сервіс недоступний або повернув некоректну відповідь.",
        (_, "ru") => "Сервис недоступен или вернул некорректный ответ.",
        _ => "Upstream service unavailable or returned an invalid response."
    };
}
