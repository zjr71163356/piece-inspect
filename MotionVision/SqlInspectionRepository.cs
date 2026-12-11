using System.Data;
using Microsoft.Data.SqlClient;

namespace MotionVision;

internal sealed record InspectionRun(Guid RunId, string SerialNumber);

internal sealed class SqlInspectionRepository(string connectionString)
{
    public async Task StartRunAsync(InspectionRun run, string mode, string? recipeName, Guid? plcJobId)
    {
        using var connection = new SqlConnection(connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = """
            SET XACT_ABORT ON;
            BEGIN TRANSACTION;
            DECLARE @WorkpieceId bigint;
            SELECT @WorkpieceId = WorkpieceId FROM dbo.Workpiece WITH (UPDLOCK, HOLDLOCK)
            WHERE SerialNumber = @SerialNumber;
            IF @WorkpieceId IS NULL
            BEGIN
                INSERT dbo.Workpiece (SerialNumber) VALUES (@SerialNumber);
                SET @WorkpieceId = CONVERT(bigint, SCOPE_IDENTITY());
            END;
            INSERT dbo.InspectionRun (RunId, WorkpieceId, PlcJobId, Mode, RecipeName, Status)
            VALUES (@RunId, @WorkpieceId, @PlcJobId, @Mode, @RecipeName, 'Running');
            COMMIT;
            """;
        command.Parameters.Add("@RunId", SqlDbType.UniqueIdentifier).Value = run.RunId;
        command.Parameters.Add("@SerialNumber", SqlDbType.NVarChar, 100).Value = run.SerialNumber;
        command.Parameters.Add("@PlcJobId", SqlDbType.UniqueIdentifier).Value = (object?)plcJobId ?? DBNull.Value;
        command.Parameters.Add("@Mode", SqlDbType.VarChar, 10).Value = mode;
        command.Parameters.Add("@RecipeName", SqlDbType.NVarChar, 60).Value = (object?)recipeName ?? DBNull.Value;
        await ExecuteAsync(command);
    }

    public async Task SavePointAsync(InspectionRun run, Guid resultId, int pointIndex, GrayFrame frame,
        InspectionRow row, string? imagePath, string json)
    {
        using var connection = new SqlConnection(connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT dbo.InspectionPointResult
                (ResultId, RunId, PointIndex, PointName, CapturedAtUtc, Verdict, Detail, X, Y, Z, ImagePath, ResultJson)
            VALUES (@ResultId, @RunId, @PointIndex, @PointName, @CapturedAtUtc, @Verdict, @Detail, @X, @Y, @Z, @ImagePath, @ResultJson);
            """;
        command.Parameters.Add("@ResultId", SqlDbType.UniqueIdentifier).Value = resultId;
        command.Parameters.Add("@RunId", SqlDbType.UniqueIdentifier).Value = run.RunId;
        command.Parameters.Add("@PointIndex", SqlDbType.Int).Value = pointIndex;
        command.Parameters.Add("@PointName", SqlDbType.NVarChar, 16).Value = row.Point;
        var capturedAt = command.Parameters.Add("@CapturedAtUtc", SqlDbType.DateTime2);
        capturedAt.Scale = 3;
        capturedAt.Value = frame.CapturedAt.ToUniversalTime();
        command.Parameters.Add("@Verdict", SqlDbType.VarChar, 8).Value = row.Result;
        command.Parameters.Add("@Detail", SqlDbType.NVarChar, -1).Value = row.Detail;
        command.Parameters.Add("@X", SqlDbType.Float).Value = row.X;
        command.Parameters.Add("@Y", SqlDbType.Float).Value = row.Y;
        command.Parameters.Add("@Z", SqlDbType.Float).Value = row.Z;
        command.Parameters.Add("@ImagePath", SqlDbType.NVarChar, -1).Value = (object?)imagePath ?? DBNull.Value;
        command.Parameters.Add("@ResultJson", SqlDbType.NVarChar, -1).Value = json;
        await ExecuteAsync(command);
    }

    public async Task FinishRunAsync(InspectionRun run, string status, bool? passed)
    {
        using var connection = new SqlConnection(connectionString);
        using var command = connection.CreateCommand();
        command.CommandText = """
            UPDATE dbo.InspectionRun SET Status = @Status, Verdict = @Verdict, FinishedAtUtc = SYSUTCDATETIME()
            WHERE RunId = @RunId AND Status = 'Running';
            IF @@ROWCOUNT <> 1 THROW 50001, 'Inspection run is missing or already closed.', 1;
            """;
        command.Parameters.Add("@RunId", SqlDbType.UniqueIdentifier).Value = run.RunId;
        command.Parameters.Add("@Status", SqlDbType.VarChar, 12).Value = status;
        command.Parameters.Add("@Verdict", SqlDbType.VarChar, 2).Value = passed switch
        {
            true => "OK",
            false => "NG",
            null => DBNull.Value
        };
        await ExecuteAsync(command);
    }

    private static async Task ExecuteAsync(SqlCommand command)
    {
        command.CommandTimeout = 5;
        await command.Connection!.OpenAsync();
        await command.ExecuteNonQueryAsync();
    }
}
