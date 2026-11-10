-- Run layers: a way to group a job's traced duct runs (for example "Flex duct 4in" and "Flex duct 7in") and give each group its own colour on the sheet.
-- A layer only changes how runs are shown, never what is counted. Additive only: one new table and one nullable column on Entity.
--
-- A run is put on a layer when it is created (found or made from its type and size); a person can move it to any other layer afterwards.

CREATE TABLE ductwork.RunLayer
(
    RunLayerId     BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_RunLayer PRIMARY KEY,
    PublicId       UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_RunLayer_PublicId DEFAULT (NEWID()) CONSTRAINT UQ_RunLayer_PublicId UNIQUE,
    JobId          BIGINT NOT NULL CONSTRAINT FK_RunLayer_Job REFERENCES ductwork.Job (JobId),
    Name           NVARCHAR(100) NOT NULL,
    -- Unique within a job ignoring case and spacing.
    NameNormalized NVARCHAR(100) NOT NULL,
    -- The colour runs on this layer are drawn in, as #rrggbb.
    Color          CHAR(7) NOT NULL,
    Revision       INT NOT NULL CONSTRAINT DF_RunLayer_Revision DEFAULT (1),
    CreatedBy      NVARCHAR(256) NOT NULL,
    CreatedUtc     DATETIME2(7) NOT NULL CONSTRAINT DF_RunLayer_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedBy      NVARCHAR(256) NULL,
    UpdatedUtc     DATETIME2(7) NULL,
    CONSTRAINT UQ_RunLayer_Job_Name UNIQUE (JobId, NameNormalized),
    CONSTRAINT CK_RunLayer_Name CHECK (LEN(LTRIM(RTRIM(Name))) > 0),
    CONSTRAINT CK_RunLayer_Color CHECK (Color LIKE '#[0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f][0-9A-Fa-f]')
);
GO

ALTER TABLE ductwork.Entity ADD RunLayerId BIGINT NULL CONSTRAINT FK_Entity_RunLayer REFERENCES ductwork.RunLayer (RunLayerId);
GO

CREATE INDEX IX_Entity_RunLayer ON ductwork.Entity (RunLayerId) WHERE RunLayerId IS NOT NULL;
GO
