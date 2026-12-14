using System.Net;
using System.Net.Http.Json;
using AccessQr.Api;
using AccessQr.Api.Errors;
using AccessQr.SharedKernel.Errors;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Xunit;

namespace AccessQr.UnitTests;

public sealed class ValidationTests
{
    [Theory]
    [InlineData(null, "Revisa los datos ingresados.", "Este campo no es válido.")]
    [InlineData("en", "Check the information you entered.", "This field is invalid.")]
    public async Task Invalid_command_returns_localized_unique_fields_without_calling_handler(
        string? language, string message, string fieldMessage)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAccessQrErrors();
        builder.Services.AddSingleton<HandlerProbe>();
        builder.Host.UseWolverine(options => Infrastructure.ApplyValidation(options, typeof(ValidationTests).Assembly),
            ExtensionDiscovery.ManualOnly);

        await using var app = builder.Build();
        app.UseAccessQrErrors();
        app.MapPost("/sample", (SampleCommand command, IMessageBus messages) => messages.InvokeAsync(command));
        await app.StartAsync();

        using var client = app.GetTestClient();
        if (language is not null)
            client.DefaultRequestHeaders.AcceptLanguage.ParseAdd(language);

        using var response = await client.PostAsJsonAsync("/sample", new SampleCommand("", 0));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var error = Assert.IsType<ApiError>(await response.Content.ReadFromJsonAsync<ApiError>());
        Assert.Equal("VALIDATION_ERROR", error.Error);
        Assert.Equal(message, error.Message);
        Assert.Null(error.Field);
        Assert.Equal(new[] { "count", "name" }, error.Fields.Select(field => field.Field).Order());
        Assert.All(error.Fields, field => Assert.Equal(fieldMessage, field.Message));
        Assert.Equal(0, app.Services.GetRequiredService<HandlerProbe>().Calls);

        using var validResponse = await client.PostAsJsonAsync("/sample", new SampleCommand("Valid", 1));
        Assert.Equal(HttpStatusCode.OK, validResponse.StatusCode);
        Assert.Equal(1, app.Services.GetRequiredService<HandlerProbe>().Calls);
    }
}

public sealed record SampleCommand(string Name, int Count);

public sealed class SampleCommandValidator : AbstractValidator<SampleCommand>
{
    public SampleCommandValidator()
    {
        RuleFor(command => command.Name).NotEmpty().MinimumLength(2);
        RuleFor(command => command.Count).GreaterThan(0);
    }
}

public sealed class HandlerProbe
{
    public int Calls { get; set; }
}

public static class SampleCommandHandler
{
    public static void Handle(SampleCommand command, HandlerProbe probe) => probe.Calls++;
}
