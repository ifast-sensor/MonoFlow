using MonoFlow.Domain;
namespace MonoFlow.Application;
// Capability self-reports the formats this build can actually produce; pages and tool schemas read it
// instead of keeping their own list, so a format that is not implemented cannot be offered.
public interface IArtifactRenderer
{
    string Engine {get;}
    IReadOnlyList<string> Formats {get;}
    byte[] Render(string format,string layout,ArtifactSnapshot snapshot);
}
public partial interface IWorkspace
{
    Task LockOpenArtifactConversationAsync(Actor a,Guid id);
    Task SaveArtifactAsync(Actor a,AgentArtifact artifact,IReadOnlyList<ArtifactSource> sources);
    Task<AgentArtifact?> ArtifactAsync(Guid company,Guid id);
    Task<IReadOnlyList<AgentArtifact>> ArtifactsAsync(Guid company,Guid conversation);
    Task SaveArtifactFileAsync(Actor a,AgentArtifact artifact,string format,byte[] data,string sha256,string snapshotHash);
    Task<AgentArtifactFile?> ArtifactFileAsync(Guid company,Guid artifactId,string format,bool contents=true);
}
