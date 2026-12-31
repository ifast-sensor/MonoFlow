using MonoFlow.Domain;
namespace MonoFlow.Application;

public partial interface IWorkspace
{
    Task<IReadOnlyList<ParameterDefinition>> ParameterDefinitionsAsync(Guid company, Guid category);
    Task SaveParameterDefinitionAsync(Actor actor, ParameterDefinition definition);
    Task<IReadOnlyList<ParameterValue>> ParameterValuesAsync(Guid company, Guid product);
    Task SaveParameterValuesAsync(Actor actor, Guid product, long version, IReadOnlyList<ParameterValue> values);
    Task<IReadOnlyList<ProductImage>> ProductImagesAsync(Guid company, Guid product);
    Task<ProductImage?> ProductImageAsync(Guid company, Guid id);
    Task AddProductImageAsync(Actor actor, Guid product, long version, byte[] data, string contentType, string caption, Guid? specification = null, long? specificationVersion = null);
    Task ChangeProductImageAsync(Actor actor, Guid product, Guid image, long version, string action, string caption, int sortOrder);
    Task<AliasSubmission?> AliasSubmissionAsync(Guid company, Guid id);
    Task SubmitAliasAsync(Actor actor, AliasSubmission submission);
    Task ReviewAliasAsync(Actor actor, Guid submission, long version, Guid? product, bool approve, string reason, bool acknowledgeAmbiguity);
    Task DisableAliasAsync(Actor actor, Guid product, long version, string term, string reason);
}
public sealed class FixedUser(Guid id) : ICurrentUser { public Task<Guid> GetIdAsync() => Task.FromResult(id); }
