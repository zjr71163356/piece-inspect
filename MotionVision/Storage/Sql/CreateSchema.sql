IF DB_ID(N'MotionVision') IS NULL
    EXEC(N'CREATE DATABASE [MotionVision]');
GO

USE [MotionVision];
GO

SET XACT_ABORT ON;
BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.Workpiece', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.Workpiece (
        WorkpieceId bigint IDENTITY CONSTRAINT PK_Workpiece PRIMARY KEY,
        SerialNumber nvarchar(100) COLLATE Latin1_General_100_BIN2 NOT NULL,
        Model nvarchar(100) NULL,
        LotNumber nvarchar(100) NULL,
        CreatedAtUtc datetime2(3) NOT NULL CONSTRAINT DF_Workpiece_CreatedAtUtc DEFAULT SYSUTCDATETIME(),
        CONSTRAINT UQ_Workpiece_SerialNumber UNIQUE (SerialNumber)
    );
END;

IF OBJECT_ID(N'dbo.InspectionRun', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.InspectionRun (
        RunId uniqueidentifier NOT NULL CONSTRAINT PK_InspectionRun PRIMARY KEY NONCLUSTERED,
        WorkpieceId bigint NOT NULL CONSTRAINT FK_InspectionRun_Workpiece REFERENCES dbo.Workpiece(WorkpieceId),
        PlcJobId uniqueidentifier NULL,
        Mode varchar(10) NOT NULL,
        RecipeName nvarchar(60) NULL,
        StartedAtUtc datetime2(3) NOT NULL CONSTRAINT DF_InspectionRun_StartedAtUtc DEFAULT SYSUTCDATETIME(),
        FinishedAtUtc datetime2(3) NULL,
        Status varchar(12) NOT NULL,
        Verdict varchar(2) NULL,
        CONSTRAINT CK_InspectionRun_Mode CHECK (Mode IN ('Recipe', 'Manual', 'Import')),
        CONSTRAINT CK_InspectionRun_Status CHECK (Status IN ('Running', 'Completed', 'Aborted', 'Emergency', 'Faulted', 'Unjudged')),
        CONSTRAINT CK_InspectionRun_Finish CHECK (
            (Status = 'Running' AND FinishedAtUtc IS NULL AND Verdict IS NULL) OR
            (Status = 'Completed' AND FinishedAtUtc IS NOT NULL AND Verdict IS NOT NULL AND Verdict IN ('OK', 'NG')) OR
            (Status IN ('Aborted', 'Emergency', 'Faulted', 'Unjudged') AND FinishedAtUtc IS NOT NULL AND Verdict IS NULL)
        )
    );
    CREATE CLUSTERED INDEX IX_InspectionRun_Workpiece_Time
        ON dbo.InspectionRun(WorkpieceId, StartedAtUtc DESC);
END;

IF OBJECT_ID(N'dbo.InspectionPointResult', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.InspectionPointResult (
        ResultId uniqueidentifier NOT NULL CONSTRAINT PK_InspectionPointResult PRIMARY KEY NONCLUSTERED,
        RunId uniqueidentifier NOT NULL CONSTRAINT FK_InspectionPointResult_Run REFERENCES dbo.InspectionRun(RunId),
        PointIndex int NOT NULL,
        PointName nvarchar(16) NOT NULL,
        CapturedAtUtc datetime2(3) NOT NULL,
        Verdict varchar(8) NOT NULL,
        Detail nvarchar(max) NOT NULL,
        X float NOT NULL,
        Y float NOT NULL,
        Z float NOT NULL,
        ImagePath nvarchar(max) NULL,
        ResultJson nvarchar(max) NOT NULL,
        CONSTRAINT UQ_InspectionPointResult_Run_Point UNIQUE CLUSTERED (RunId, PointIndex),
        CONSTRAINT CK_InspectionPointResult_Verdict CHECK (Verdict IN ('OK', 'NG', 'Unjudged')),
        CONSTRAINT CK_InspectionPointResult_Json CHECK (ISJSON(ResultJson) = 1)
    );
END;

COMMIT;
GO
