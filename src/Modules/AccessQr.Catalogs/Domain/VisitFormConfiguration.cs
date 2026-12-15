using AccessQr.SharedKernel.Domain;

namespace AccessQr.Catalogs.Domain;

public sealed class VisitFormConfiguration(DateTimeOffset updatedAt) : Entity
{
    public const int DefaultMaxVisitorsPerRequest = 10;

    public int MaxVisitorsPerRequest { get; private set; } = DefaultMaxVisitorsPerRequest;
    public int Version { get; private set; } = 1;
    public DateTimeOffset UpdatedAt { get; private set; } = updatedAt;
    public Guid? UpdatedBy { get; private set; }
    public List<VisitFormField> Fields { get; } = [];

    public void RecordUpdate(DateTimeOffset now, Guid actor, int maxVisitorsPerRequest)
    {
        MaxVisitorsPerRequest = maxVisitorsPerRequest;
        Version++;
        UpdatedAt = now;
        UpdatedBy = actor;
    }
}

public sealed class VisitFormField(
    Guid configurationId, string section, string? key, string name, bool locked, int order) : Entity
{
    public Guid ConfigurationId { get; private set; } = configurationId;
    public string Section { get; private set; } = section;
    public string? Key { get; private set; } = key;
    public string Name { get; private set; } = name;
    public bool Predefined { get; private set; } = true;
    public bool Locked { get; private set; } = locked;
    public bool Enabled { get; private set; } = true;
    public bool Required { get; private set; } = locked;
    public string? Type { get; private set; }
    public int Order { get; private set; } = order;
    public DateTimeOffset? CreatedAt { get; private set; }
    public DateTimeOffset? DeletedAt { get; private set; }

    internal static VisitFormField CreateCustom(Guid configurationId, string section, string name, string type,
        int order, DateTimeOffset now) =>
        new(configurationId, section, null, name, false, order)
        {
            Predefined = false,
            Type = type,
            CreatedAt = now
        };

    internal void Rename(string name) => Name = name;

    internal void Delete(DateTimeOffset now) => DeletedAt = now;

    public void SetFlags(bool enabled, bool required)
    {
        Enabled = enabled;
        Required = required;
    }
}
