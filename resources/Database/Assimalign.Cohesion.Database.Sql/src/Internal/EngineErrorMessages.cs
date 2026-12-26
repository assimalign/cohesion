using ModelErrorMessages = Assimalign.Cohesion.Database.Sql.ErrorMessages;

// Deviates from RootNamespace: this assembly-local binding belongs to the shared Engine module
// and keeps its owning Database namespace, as the module's linked types do.
namespace Assimalign.Cohesion.Database;

// Forward only to this assembly's build-generated accessor; no cross-assembly internal access.
internal static class EngineErrorMessages
{
    internal static string DatabaseCreationFailed => ModelErrorMessages.DatabaseCreationFailed;
    internal static string DatabaseOpenFailed => ModelErrorMessages.DatabaseOpenFailed;
    internal static string DatabaseStillOpening => ModelErrorMessages.DatabaseStillOpening;
    internal static string StorageFormatRefused => ModelErrorMessages.EngineRefuseStorageFormatFailure;
    internal static string DatabaseFilesBusy => ModelErrorMessages.DatabaseFilesBusy;
    internal static string DatabaseFilesNoExclusiveLocks => ModelErrorMessages.DatabaseFilesNoExclusiveLocks;
    internal static string DatabaseFilesInspectionFailed => ModelErrorMessages.DatabaseFilesInspectionFailed;
    internal static string DatabaseFilesWithoutData => ModelErrorMessages.DatabaseFilesWithoutData;
    internal static string SessionDatabaseClosed => ModelErrorMessages.SessionDatabaseClosed;
    internal static string RootForeignEntry => ModelErrorMessages.RootForeignEntry;
    internal static string RootInspectionFailed => ModelErrorMessages.RootInspectionFailed;
    internal static string RootModeChangeFailed => ModelErrorMessages.RootModeChangeFailed;
    internal static string RecoveredViewRequired => ModelErrorMessages.RecoveredViewRequired;
    internal static string BuilderStateEnsureMutableFailure => ModelErrorMessages.BuilderStateEnsureMutableFailure;
    internal static string DatabaseDeclarationsDeclareFailure => ModelErrorMessages.DatabaseDeclarationsDeclareFailure;
    internal static string DatabaseDeclarationsRefuseDropFailure => ModelErrorMessages.DatabaseDeclarationsRefuseDropFailure;
    internal static string DatabaseMemoryFilesThrowIfOpenFailure => ModelErrorMessages.DatabaseMemoryFilesThrowIfOpenFailure;
    internal static string DatabaseMemoryFilesTryOpenFailure => ModelErrorMessages.DatabaseMemoryFilesTryOpenFailure;
    internal static string DeclarationsAlreadyDeclaredFailure => ModelErrorMessages.DeclarationsAlreadyDeclaredFailure;
    internal static string EngineBuilderStateBeginBuildFailure => ModelErrorMessages.EngineBuilderStateBeginBuildFailure;
    internal static string EngineBuilderStateCompleteFailure => ModelErrorMessages.EngineBuilderStateCompleteFailure;
    internal static string EngineBuilderStateProduceFailure => ModelErrorMessages.EngineBuilderStateProduceFailure;
    internal static string EngineBuilderStateProduceFailure2 => ModelErrorMessages.EngineBuilderStateProduceFailure2;
    internal static string EngineOptionChecksRefuseFailure => ModelErrorMessages.EngineOptionChecksRefuseFailure;
    internal static string StateThrowIfPendingUnattachedFailure => ModelErrorMessages.StateThrowIfPendingUnattachedFailure;
    internal static string EngineDescription => ModelErrorMessages.EngineDescription;
    internal static string OptionPositiveRequirement => ModelErrorMessages.OptionPositiveRequirement;
    internal static string OptionNonnegativeRequirement => ModelErrorMessages.OptionNonnegativeRequirement;
    internal static string OptionMaximumRequirement => ModelErrorMessages.OptionMaximumRequirement;
    internal static string BufferPoolCapacityRequirement => ModelErrorMessages.BufferPoolCapacityRequirement;
    internal static string JournalCheckpointMinimum => ModelErrorMessages.JournalCheckpointMinimum;
    internal static string FileNamesOrphanDirectory => ModelErrorMessages.FileNamesOrphanDirectory;
    internal static string PrincipalAlreadyDeclared => ModelErrorMessages.PrincipalAlreadyDeclared;
    internal static string PrincipalOriginAlreadyDeclared => ModelErrorMessages.PrincipalOriginAlreadyDeclared;
    internal static string PrincipalWithoutOrigin => ModelErrorMessages.PrincipalWithoutOrigin;
    internal static string PrincipalRecordInvalid => ModelErrorMessages.PrincipalRecordInvalid;
    internal static string LoginMethodMissing => ModelErrorMessages.LoginMethodMissing;
    internal static string LoginMethodRefused => ModelErrorMessages.LoginMethodRefused;
    internal static string LoginMessageMalformed => ModelErrorMessages.LoginMessageMalformed;
    internal static string PasswordsUnavailable => ModelErrorMessages.PasswordsUnavailable;
    internal static string PrincipalUnknown => ModelErrorMessages.PrincipalUnknown;
    internal static string PrincipalWithoutPassword => ModelErrorMessages.PrincipalWithoutPassword;
    internal static string PasswordUnproven => ModelErrorMessages.PasswordUnproven;
    internal static string CallerWithoutPrincipal => ModelErrorMessages.CallerWithoutPrincipal;
    internal static string CallerWithoutPrincipalDetail => ModelErrorMessages.CallerWithoutPrincipalDetail;
    internal static string StartupExpected => ModelErrorMessages.StartupFrameExpected;
    internal static string ProtocolVersionUnsupported => ModelErrorMessages.ProtocolVersionUnsupported;
    internal static string EngineUnavailable => ModelErrorMessages.DatabaseServerEngineUnavailable;
    internal static string DatabaseNotFound => ModelErrorMessages.HandshakeDatabaseMissing;
    internal static string AuthenticationResponseExpected => ModelErrorMessages.AuthenticationResponseExpected;
    internal static string AuthenticationFailed => ModelErrorMessages.PrincipalAuthenticationFailed;
}
