using FluentValidation;
using TrustSimBackend.Application.Features.Sim.DTOs.Requests;

namespace TrustSimBackend.Application.Features.Sim.Validators;

public class UpdateSimPriceCommandValidator : AbstractValidator<UpdateSimPriceCommand>
{
    public UpdateSimPriceCommandValidator()
    {
        RuleFor(v => v.SimId)
            .NotEmpty().WithMessage("Id SIM không được để trống.");

        RuleFor(v => v.Price)
            .GreaterThan(0m).WithMessage("Giá niêm yết phải lớn hơn 0.");
    }
}
