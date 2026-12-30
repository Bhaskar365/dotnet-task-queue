-- Job log for the report queue.
--
-- Only needed if you configure ConnectionStrings:JobLog. Without one the API uses
-- the in-memory repository and needs no database at all.

IF OBJECT_ID('dbo.JobLog', 'U') IS NOT NULL
    DROP TABLE dbo.JobLog;
GO

CREATE TABLE dbo.JobLog
(
    JobId           UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_JobLog PRIMARY KEY,
    ReportName      NVARCHAR(80)     NOT NULL,
    RequestedBy     NVARCHAR(60)     NOT NULL,

    -- Queued | Processing | Completed | Failed | Stalled
    State           NVARCHAR(20)     NOT NULL,

    CreatedOnUtc    DATETIME2(3)     NOT NULL,

    -- NULL until the worker picks the job up. The stalled-job sweep measures age
    -- from here, not from CreatedOnUtc: time spent waiting in the queue is not
    -- evidence of a fault, and using CreatedOnUtc would close out healthy jobs
    -- that happened to sit behind a long report.
    StartedOnUtc    DATETIME2(3)     NULL,

    CompletedOnUtc  DATETIME2(3)     NULL,
    OutputPath      NVARCHAR(400)    NULL,
    Error           NVARCHAR(1000)   NULL,

    -- Where a running job has got to, e.g. 'Section 2 of 5: South'. Written while
    -- Processing and cleared on completion, so a finished job does not display a
    -- stage it has long since passed.
    Progress        NVARCHAR(200)    NULL,

    CONSTRAINT CK_JobLog_State CHECK
        (State IN ('Queued', 'Processing', 'Completed', 'Failed', 'Stalled'))
);
GO

-- The sweep filters on State and StartedOnUtc together, so the index covers both.
CREATE INDEX IX_JobLog_State_StartedOnUtc
    ON dbo.JobLog (State, StartedOnUtc)
    INCLUDE (JobId);
GO

-- The dashboard lists most recent first.
CREATE INDEX IX_JobLog_CreatedOnUtc
    ON dbo.JobLog (CreatedOnUtc DESC);
GO
