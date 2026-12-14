using Wolverine;
using Wolverine.FluentValidation;

namespace AccessQr.SharedKernel.Validation;

public static class ModuleValidation
{
    public static void UseModuleValidation(this WolverineOptions options) =>
        options.UseFluentValidation();
}
