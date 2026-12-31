namespace MonoFlow.Domain;
public static class FileUploadLimits
{
 public const int MaximumBytes=50*1024*1024;
 // Raising this also needs a migration: agent_turn_files_position_check caps the stored ordinal.
 public const int MessageFiles=20;
}
