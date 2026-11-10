-- Waste allowance and rounding flags on the count sheet. These are a person's own settings on top of a count that is computed, never typed: the counts themselves are
-- unchanged, and the allowance, pack counts and flags are shown beside them as information. Additive only: two new tables.

-- One row per job: the allowance applied to every line that has none of its own, and how much leftover in the last pack of a run is worth a warning.
CREATE TABLE ductwork.JobCountSetting
(
    JobId               BIGINT NOT NULL CONSTRAINT PK_JobCountSetting PRIMARY KEY CONSTRAINT FK_JobCountSetting_Job REFERENCES ductwork.Job (JobId),
    DefaultWastePercent DECIMAL(6,2) NOT NULL CONSTRAINT DF_JobCountSetting_Waste DEFAULT (0),
    LeftoverFlagPercent DECIMAL(6,2) NOT NULL CONSTRAINT DF_JobCountSetting_Flag DEFAULT (15),
    UpdatedBy           NVARCHAR(256) NOT NULL,
    UpdatedUtc          DATETIME2(7) NOT NULL CONSTRAINT DF_JobCountSetting_Updated DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT CK_JobCountSetting_Waste CHECK (DefaultWastePercent >= 0 AND DefaultWastePercent <= 200),
    CONSTRAINT CK_JobCountSetting_Flag CHECK (LeftoverFlagPercent >= 0 AND LeftoverFlagPercent <= 100)
);
GO

-- A waste allowance for one line of the totals. The line is named by its normalised key (the same text the count sheet gives it), so the allowance follows the line
-- and not any one item on it. No row means the job's default applies.
CREATE TABLE ductwork.TotalLineSetting
(
    LineSettingId BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_TotalLineSetting PRIMARY KEY,
    JobId         BIGINT NOT NULL CONSTRAINT FK_TotalLineSetting_Job REFERENCES ductwork.Job (JobId),
    LineKey       NVARCHAR(450) NOT NULL,
    WastePercent  DECIMAL(6,2) NOT NULL,
    UpdatedBy     NVARCHAR(256) NOT NULL,
    UpdatedUtc    DATETIME2(7) NOT NULL CONSTRAINT DF_TotalLineSetting_Updated DEFAULT (SYSUTCDATETIME()),
    CONSTRAINT UQ_TotalLineSetting_Job_Line UNIQUE (JobId, LineKey),
    CONSTRAINT CK_TotalLineSetting_Waste CHECK (WastePercent >= 0 AND WastePercent <= 200),
    CONSTRAINT CK_TotalLineSetting_Key CHECK (LEN(LineKey) > 0)
);
GO
