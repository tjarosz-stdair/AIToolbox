-- The products a job's items are bought as (for example "7 in flex duct, 25 ft bag"). Each job holds its own list: items are typed in by hand today, and later
-- looked up from the ERP, in which case a copy of what the ERP said is kept on the row (Source 'P21', ExternalSnapshotJson) so the job never changes under a person
-- when the ERP does. Additive only: one new table and one nullable column.

CREATE TABLE ductwork.JobProduct
(
    ProductId            BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_JobProduct PRIMARY KEY,
    PublicId             UNIQUEIDENTIFIER NOT NULL CONSTRAINT DF_JobProduct_PublicId DEFAULT (NEWID()) CONSTRAINT UQ_JobProduct_PublicId UNIQUE,
    JobId                BIGINT NOT NULL CONSTRAINT FK_JobProduct_Job REFERENCES ductwork.Job (JobId),
    -- The ERP item id or the vendor's part number, as the person knows it. Optional while products are typed by hand.
    ItemCode             NVARCHAR(100) NULL,
    Name                 NVARCHAR(200) NOT NULL,
    -- Unique within a job ignoring case and spacing.
    NameNormalized       NVARCHAR(200) NOT NULL,
    Description          NVARCHAR(400) NULL,
    -- How much one pack holds, in PackUnit: 25 and 'LF' for a 25 ft bag, 1 and 'EA' for a boot sold singly.
    PackQuantity         DECIMAL(18,4) NOT NULL,
    PackUnit             VARCHAR(2) NOT NULL,
    Source               VARCHAR(10) NOT NULL CONSTRAINT DF_JobProduct_Source DEFAULT ('Manual'),
    ExternalSnapshotJson NVARCHAR(MAX) NULL,
    ExternalSyncedUtc    DATETIME2(7) NULL,
    IsActive             BIT NOT NULL CONSTRAINT DF_JobProduct_IsActive DEFAULT (1),
    Revision             INT NOT NULL CONSTRAINT DF_JobProduct_Revision DEFAULT (1),
    CreatedBy            NVARCHAR(256) NOT NULL,
    CreatedUtc           DATETIME2(7) NOT NULL CONSTRAINT DF_JobProduct_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedBy            NVARCHAR(256) NULL,
    UpdatedUtc           DATETIME2(7) NULL,
    CONSTRAINT UQ_JobProduct_Job_Name UNIQUE (JobId, NameNormalized),
    CONSTRAINT CK_JobProduct_Name CHECK (LEN(LTRIM(RTRIM(Name))) > 0),
    CONSTRAINT CK_JobProduct_Pack CHECK (PackQuantity > 0),
    CONSTRAINT CK_JobProduct_Unit CHECK (PackUnit IN ('EA', 'LF', 'SF')),
    CONSTRAINT CK_JobProduct_Source CHECK (Source IN ('Manual', 'P21')),
    CONSTRAINT CK_JobProduct_Snapshot CHECK (ExternalSnapshotJson IS NULL OR ISJSON(ExternalSnapshotJson) = 1),
    -- A looked-up product says what it was looked up as.
    CONSTRAINT CK_JobProduct_ExternalHasCode CHECK (Source = 'Manual' OR ItemCode IS NOT NULL)
);
GO

ALTER TABLE ductwork.Entity ADD JobProductId BIGINT NULL CONSTRAINT FK_Entity_JobProduct REFERENCES ductwork.JobProduct (ProductId);
GO

CREATE INDEX IX_Entity_JobProduct ON ductwork.Entity (JobProductId) WHERE JobProductId IS NOT NULL;
GO
