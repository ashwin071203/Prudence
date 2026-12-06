using System.Net.Mail;

namespace Prudence.Api.Common;

/// <summary>Small explicit validator: collects field errors and turns them into RFC 9457 validation problems.</summary>
public sealed class Validator
{
    private readonly Dictionary<string, List<string>> _errors = new(StringComparer.OrdinalIgnoreCase);

    public Validator Required(string field, string? value, int max = 200, int min = 1)
    {
        if (string.IsNullOrWhiteSpace(value)) Add(field, "This field is required.");
        else if (value.Trim().Length < min) Add(field, $"Use at least {min} characters.");
        else if (value.Length > max) Add(field, $"Use at most {max} characters.");
        return this;
    }

    public Validator Optional(string field, string? value, int max)
    {
        if (value is not null && value.Length > max) Add(field, $"Use at most {max} characters.");
        return this;
    }

    public Validator Email(string field, string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Length > 320 || !MailAddress.TryCreate(value.Trim(), out var m) || m.Address != value.Trim() || !value.Contains('.'))
            Add(field, "Enter a valid email address.");
        return this;
    }

    public Validator Must(bool condition, string field, string message)
    {
        if (!condition) Add(field, message);
        return this;
    }

    public void Add(string field, string message)
    {
        if (!_errors.TryGetValue(field, out var list)) _errors[field] = list = [];
        list.Add(message);
    }

    public bool IsValid => _errors.Count == 0;

    public IResult Problem() => Results.ValidationProblem(_errors.ToDictionary(k => k.Key, v => v.Value.ToArray()));
}

public static class Problems
{
    public static IResult NotFound(string what) => Results.Problem(statusCode: 404, title: $"{what} not found.");
    public static IResult Conflict(string detail) => Results.Problem(statusCode: 409, title: "Conflict", detail: detail);
    public static IResult Forbidden(string detail) => Results.Problem(statusCode: 403, title: "Permission denied", detail: detail);
    public static IResult Unauthorized(string detail) => Results.Problem(statusCode: 401, title: "Not signed in", detail: detail);
}
