using AccessQr.SharedKernel.Domain;

namespace AccessQr.Catalogs.Domain;

public sealed class RejectionReason(string code, string name, int order) : Entity
{
    public string Code { get; private set; } = code;
    public string Name { get; private set; } = name;
    public bool Active { get; private set; } = true;
    public int Order { get; private set; } = order;

    public void SetActive(bool active) => Active = active;
}
