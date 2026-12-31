using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.ComponentModel.DataAnnotations;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;

using Microsoft.Extensions.Validation;

namespace I18Next.Net.DataAnnotations.MinimalApis;

#if NET11_0_OR_GREATER
internal sealed class I18NextValidatableParameterInfo(IValidatableParameterInfo validatableInfo, ParameterInfo parameterInfo, I18NextValidationLocalizer localizer)
    : IValidatableParameterInfo
#else
internal sealed class I18NextValidatableParameterInfo(IValidatableInfo validatableInfo, ParameterInfo parameterInfo, I18NextValidationLocalizer localizer)
    : IValidatableInfo
#endif
{
    private static readonly ConcurrentDictionary<(Type Type, string Name), ValidatableMember> Members = new();
    private static readonly ConcurrentDictionary<Type, ValidationAttribute[]> TypeAttributes = new();

    private readonly I18NextValidationLocalizer _localizer = localizer;
    private readonly Lazy<ValidationAttribute[]> _parameterAttributes = new(() => parameterInfo.GetCustomAttributes<ValidationAttribute>(true).ToArray());
    private readonly ParameterInfo _parameterInfo = parameterInfo;
#if NET11_0_OR_GREATER
    private readonly IValidatableParameterInfo _validatableInfo = validatableInfo;

    public void Validate(object value, ValidateContext context)
    {
        var innerContext = CreateContext(context);

        _validatableInfo.Validate(value, innerContext);

        AddTranslatedErrors(context, innerContext, value);
    }

    public async Task ValidateAsync(object value, ValidateContext context, CancellationToken cancellationToken)
    {
        var innerContext = CreateContext(context);

        await _validatableInfo.ValidateAsync(value, innerContext, cancellationToken).ConfigureAwait(false);

        AddTranslatedErrors(context, innerContext, value);
    }

    private static ValidateContext CreateContext(ValidateContext context)
    {
        return new ValidateContext
        {
            ServiceProvider = context.ServiceProvider,
            ValidationOptions = context.ValidationOptions,
            CurrentValidationPath = context.CurrentValidationPath,
            CurrentDepth = context.CurrentDepth
        };
    }

    private void AddTranslatedErrors(ValidateContext context, ValidateContext innerContext, object value)
    {
        if (innerContext.ValidationErrors == null)
            return;

        foreach (var errors in innerContext.ValidationErrors.Values)
        {
            foreach (var error in errors)
                context.AddValidationError(TranslateError(error, value));
        }
    }

    private ValidationAttribute FindAttribute(List<(ValidationAttribute Attribute, object Value)> candidates, ValidationError error, object value,
        string displayName)
    {
        var validationContext = new ValidationContext(error.Container ?? value ?? _parameterInfo) { DisplayName = displayName, MemberName = error.Name };

        return candidates.FirstOrDefault(c => ProducesMessage(c.Attribute, c.Value, validationContext, error.ErrorMessage)).Attribute;
    }

    private ValidationError TranslateError(ValidationError error, object value)
    {
        var member = error.Container == null ? null : Members.GetOrAdd((error.Container.GetType(), error.Name), CreateMember);
        var displayAttribute = member == null ? _parameterInfo.GetCustomAttribute<DisplayAttribute>() : member.DisplayAttribute;
        var displayName = displayAttribute?.GetName() ?? error.Name;
        var translatedDisplayName = _localizer.GetDisplayName(member?.DisplayName ?? displayName);
        var candidates = GetCandidates(error.Container, member, _parameterAttributes.Value, value).ToList();
        var attribute = FindAttribute(candidates, error, value, displayName) ?? FindAttribute(candidates, error, value, translatedDisplayName);

        if (attribute == null)
            return error;

        return new ValidationError
        {
            Name = error.Name,
            Path = error.Path,
            Container = error.Container,
            ErrorMessage = _localizer.GetErrorMessage(attribute, translatedDisplayName) ?? attribute.FormatErrorMessage(translatedDisplayName)
        };
    }
#else
    private readonly IValidatableInfo _validatableInfo = validatableInfo;

    public async Task ValidateAsync(object value, ValidateContext context, CancellationToken cancellationToken)
    {
        Action<ValidationErrorContext> translateErrors = error => TranslateErrors(context, error, value);

        context.OnValidationError += translateErrors;

        try
        {
            await _validatableInfo.ValidateAsync(value, context, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            context.OnValidationError -= translateErrors;
        }
    }

    private void TranslateErrors(ValidateContext context, ValidationErrorContext error, object value)
    {
        if (context.ValidationErrors == null || !context.ValidationErrors.TryGetValue(error.Path, out var messages))
            return;

        var member = error.Container == null ? null : Members.GetOrAdd((error.Container.GetType(), error.Name), CreateMember);
        var candidates = GetCandidates(error.Container, member, _parameterAttributes.Value, value).ToList();
        var displayName = context.ValidationContext.DisplayName;
        string translatedDisplayName = null;

        foreach (var message in error.Errors.ToArray())
        {
            var attribute = candidates.FirstOrDefault(c => ProducesMessage(c.Attribute, c.Value, context.ValidationContext, message)).Attribute;
            var index = attribute == null ? -1 : Array.LastIndexOf(messages, message);

            if (index < 0)
                continue;

            translatedDisplayName ??= _localizer.GetDisplayName(member?.DisplayName ?? displayName);
            messages[index] = _localizer.GetErrorMessage(attribute, translatedDisplayName) ?? attribute.FormatErrorMessage(translatedDisplayName);
        }
    }
#endif

    private static ValidatableMember CreateMember((Type Type, string Name) key)
    {
        var property = key.Type.GetProperties().FirstOrDefault(p => p.Name == key.Name && p.GetIndexParameters().Length == 0);
        var parameter = key.Type.GetConstructors()
            .SelectMany(c => c.GetParameters())
            .FirstOrDefault(p => string.Equals(p.Name, key.Name, StringComparison.OrdinalIgnoreCase));

        var attributes = new List<ValidationAttribute>();
        var displayAttribute = property?.GetCustomAttribute<DisplayAttribute>() ?? parameter?.GetCustomAttribute<DisplayAttribute>();

        if (property != null)
            attributes.AddRange(property.GetCustomAttributes<ValidationAttribute>(true));

        if (parameter != null)
            attributes.AddRange(parameter.GetCustomAttributes<ValidationAttribute>(true));

        return new ValidatableMember(property, [.. attributes], displayAttribute);
    }

    private static IEnumerable<(ValidationAttribute Attribute, object Value)> GetCandidates(object container, ValidatableMember member,
        ValidationAttribute[] parameterAttributes, object value)
    {
        if (container == null)
            return parameterAttributes.Select(a => (a, value));

        var typeAttributes = TypeAttributes.GetOrAdd(container.GetType(), t => t.GetCustomAttributes<ValidationAttribute>(true).ToArray());
        var propertyValue = member.Property?.GetValue(container);

        return member.Attributes.Select(a => (a, propertyValue)).Concat(typeAttributes.Select(a => (a, container)));
    }

    private static bool ProducesMessage(ValidationAttribute attribute, object value, ValidationContext validationContext, string message)
    {
        try
        {
            return attribute.GetValidationResult(value, validationContext)?.ErrorMessage == message;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private sealed class ValidatableMember(PropertyInfo property, ValidationAttribute[] attributes, DisplayAttribute displayAttribute)
    {
        public ValidationAttribute[] Attributes { get; } = attributes;

        public DisplayAttribute DisplayAttribute { get; } = displayAttribute;

        public string DisplayName { get; } = displayAttribute?.ResourceType == null ? displayAttribute?.Name : null;

        public PropertyInfo Property { get; } = property;
    }
}
