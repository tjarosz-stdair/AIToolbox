-- Document Q&A: knowledge bases, the documents synced into them, ingest logging, and per-question traces.
-- Applied by DocsMigrationService (Docs:RunMigrationsOnStartup) through MigrationRunner with schema 'docs'.
-- Additive only: a new schema, plus one disabled ToolDefinitions row for the first knowledge base.

CREATE TABLE docs.KnowledgeBases
(
    KbKey               NVARCHAR(60)   NOT NULL CONSTRAINT PK_KnowledgeBases PRIMARY KEY,
    DisplayName         NVARCHAR(150)  NOT NULL,
    Description         NVARCHAR(1000) NULL,
    -- The dbo.ToolDefinitions row whose allow list decides who may ask this knowledge base.
    ToolKey             NVARCHAR(80)   NOT NULL,
    -- Where the documents live: a SharePoint site, a document library in it, and a folder in that library ('' = whole library).
    SiteUrl             NVARCHAR(400)  NOT NULL,
    LibraryName         NVARCHAR(200)  NOT NULL,
    FolderPath          NVARCHAR(400)  NOT NULL CONSTRAINT DF_KnowledgeBases_FolderPath DEFAULT (N''),
    FileExtensions      NVARCHAR(200)  NOT NULL CONSTRAINT DF_KnowledgeBases_FileExtensions DEFAULT (N'.pdf'),
    -- Optional extra regex for this library's model numbers, added to the built-in pattern.
    ModelNumberPattern  NVARCHAR(400)  NULL,
    SyncIntervalMinutes INT            NOT NULL CONSTRAINT DF_KnowledgeBases_SyncInterval DEFAULT (1440),
    IsEnabled           BIT            NOT NULL CONSTRAINT DF_KnowledgeBases_IsEnabled DEFAULT (0),
    -- Resolved from SiteUrl/LibraryName/FolderPath on the first sync; cleared when those change.
    SiteId              NVARCHAR(300)  NULL,
    DriveId             NVARCHAR(200)  NULL,
    FolderItemId        NVARCHAR(200)  NULL,
    CreatedUtc          DATETIME2      NOT NULL CONSTRAINT DF_KnowledgeBases_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedUtc          DATETIME2      NOT NULL CONSTRAINT DF_KnowledgeBases_UpdatedUtc DEFAULT (SYSUTCDATETIME())
);

CREATE UNIQUE INDEX UX_KnowledgeBases_ToolKey ON docs.KnowledgeBases (ToolKey);

CREATE TABLE docs.SyncState
(
    KbKey                NVARCHAR(60)  NOT NULL CONSTRAINT PK_SyncState PRIMARY KEY
                         CONSTRAINT FK_SyncState_KnowledgeBases REFERENCES docs.KnowledgeBases (KbKey),
    DeltaLink            NVARCHAR(MAX) NULL,
    LastSyncStartedUtc   DATETIME2     NULL,
    LastSyncCompletedUtc DATETIME2     NULL,
    LastSyncStatus       NVARCHAR(30)  NULL,
    -- Set by "Sync now" / "Full re-sync" on the admin page; the sync service picks it up within a minute.
    SyncRequestedUtc     DATETIME2     NULL,
    FullResyncRequested  BIT           NOT NULL CONSTRAINT DF_SyncState_FullResync DEFAULT (0),
    -- The folders inside the knowledge base's folder: {"itemId":{"p":"parentId","n":"name"}}. Graph's SharePoint delta reports only
    -- a changed item's parent id, not its path, so this map is how a change is placed inside (or outside) the knowledge base.
    FoldersJson          NVARCHAR(MAX) NULL
);

CREATE TABLE docs.Documents
(
    Id                BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_Documents PRIMARY KEY,
    KbKey             NVARCHAR(60)    NOT NULL CONSTRAINT FK_Documents_KnowledgeBases REFERENCES docs.KnowledgeBases (KbKey),
    DriveItemId       NVARCHAR(200)   NOT NULL,
    ParentItemId      NVARCHAR(200)   NULL,
    FileName          NVARCHAR(400)   NOT NULL,
    -- The title Document Intelligence found on the first page, else the file name without its extension.
    Title             NVARCHAR(500)   NULL,
    FolderPath        NVARCHAR(1000)  NOT NULL,
    WebUrl            NVARCHAR(2000)  NOT NULL,
    -- SharePoint's content tag (cTag): changes when the file's content changes, not when it is renamed.
    ETag              NVARCHAR(200)   NULL,
    SizeBytes         BIGINT          NULL,
    SourceModifiedUtc DATETIME2       NULL,
    -- Pending, Indexed, Failed, Skipped (not a supported file / too large), Deleted (gone from SharePoint).
    Status            NVARCHAR(20)    NOT NULL,
    StatusReason      NVARCHAR(400)   NULL,
    -- The ETag the index currently reflects. A document is re-indexed only when ETag <> IndexedETag.
    IndexedETag       NVARCHAR(200)   NULL,
    PageCount         INT             NULL,
    EmptyPageCount    INT             NULL,
    -- Page numbers where extraction recovered no text: usually a bad scan.
    EmptyPages        NVARCHAR(MAX)   NULL,
    TableCount        INT             NULL,
    ChunkCount        INT             NULL,
    ModelNumbers      NVARCHAR(MAX)   NULL,
    ExtractModel      NVARCHAR(60)    NULL,
    ExtractRequestId  NVARCHAR(200)   NULL,
    ExtractCostUsd    DECIMAL(12, 6)  NULL,
    EmbeddingTokens   INT             NULL,
    LastIndexedUtc    DATETIME2       NULL,
    LastError         NVARCHAR(MAX)   NULL,
    FailureCount      INT             NOT NULL CONSTRAINT DF_Documents_FailureCount DEFAULT (0),
    CreatedUtc        DATETIME2       NOT NULL CONSTRAINT DF_Documents_CreatedUtc DEFAULT (SYSUTCDATETIME()),
    UpdatedUtc        DATETIME2       NOT NULL CONSTRAINT DF_Documents_UpdatedUtc DEFAULT (SYSUTCDATETIME())
);

CREATE UNIQUE INDEX UX_Documents_Kb_DriveItem ON docs.Documents (KbKey, DriveItemId);
CREATE INDEX IX_Documents_Kb_Status ON docs.Documents (KbKey, Status);

-- The extracted Markdown, kept so a change to chunking or embeddings can rebuild the index without paying for extraction again.
CREATE TABLE docs.DocumentContent
(
    DocumentId      BIGINT        NOT NULL CONSTRAINT PK_DocumentContent PRIMARY KEY
                    CONSTRAINT FK_DocumentContent_Documents REFERENCES docs.Documents (Id),
    ExtractedETag   NVARCHAR(200) NULL,
    Markdown        NVARCHAR(MAX) NOT NULL,
    -- JSON array of [pageNumber, startOffset, length] spans into Markdown.
    PageSpansJson   NVARCHAR(MAX) NOT NULL,
    ExtractedUtc    DATETIME2     NOT NULL CONSTRAINT DF_DocumentContent_ExtractedUtc DEFAULT (SYSUTCDATETIME())
);

-- The passages in the search index, mirrored here so a trace can show exactly what the model was given
-- and the document inspector can show a document's passages without querying the index.
CREATE TABLE docs.Chunks
(
    ChunkId       NVARCHAR(100)  NOT NULL CONSTRAINT PK_Chunks PRIMARY KEY,
    DocumentId    BIGINT         NOT NULL CONSTRAINT FK_Chunks_Documents REFERENCES docs.Documents (Id),
    KbKey         NVARCHAR(60)   NOT NULL,
    Ordinal       INT            NOT NULL,
    PageStart     INT            NOT NULL,
    PageEnd       INT            NOT NULL,
    Heading       NVARCHAR(500)  NULL,
    Content       NVARCHAR(MAX)  NOT NULL,
    ContentHash   CHAR(64)       NOT NULL,
    TokenEstimate INT            NOT NULL,
    ModelNumbers  NVARCHAR(MAX)  NULL,
    CreatedUtc    DATETIME2      NOT NULL CONSTRAINT DF_Chunks_CreatedUtc DEFAULT (SYSUTCDATETIME())
);

CREATE INDEX IX_Chunks_Document ON docs.Chunks (DocumentId, Ordinal);

CREATE TABLE docs.IngestRuns
(
    Id                BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_IngestRuns PRIMARY KEY,
    KbKey             NVARCHAR(60)   NOT NULL,
    TriggerKind       NVARCHAR(20)   NOT NULL,  -- Scheduled, Manual, FullResync, SingleDocument
    RequestedBy       NVARCHAR(320)  NULL,
    StartedUtc        DATETIME2      NOT NULL CONSTRAINT DF_IngestRuns_StartedUtc DEFAULT (SYSUTCDATETIME()),
    CompletedUtc      DATETIME2      NULL,
    Status            NVARCHAR(20)   NOT NULL,  -- Running, Succeeded, CompletedWithErrors, Failed
    FilesSeen         INT            NOT NULL CONSTRAINT DF_IngestRuns_FilesSeen DEFAULT (0),
    Added             INT            NOT NULL CONSTRAINT DF_IngestRuns_Added DEFAULT (0),
    Changed           INT            NOT NULL CONSTRAINT DF_IngestRuns_Changed DEFAULT (0),
    Unchanged         INT            NOT NULL CONSTRAINT DF_IngestRuns_Unchanged DEFAULT (0),
    Deleted           INT            NOT NULL CONSTRAINT DF_IngestRuns_Deleted DEFAULT (0),
    Skipped           INT            NOT NULL CONSTRAINT DF_IngestRuns_Skipped DEFAULT (0),
    Failed            INT            NOT NULL CONSTRAINT DF_IngestRuns_Failed DEFAULT (0),
    PagesExtracted    INT            NOT NULL CONSTRAINT DF_IngestRuns_Pages DEFAULT (0),
    ExtractCostUsd    DECIMAL(12, 6) NOT NULL CONSTRAINT DF_IngestRuns_ExtractCost DEFAULT (0),
    EmbeddingTokens   BIGINT         NOT NULL CONSTRAINT DF_IngestRuns_EmbeddingTokens DEFAULT (0),
    EmbeddingCostUsd  DECIMAL(12, 6) NOT NULL CONSTRAINT DF_IngestRuns_EmbeddingCost DEFAULT (0),
    Error             NVARCHAR(MAX)  NULL
);

CREATE INDEX IX_IngestRuns_Kb_Started ON docs.IngestRuns (KbKey, StartedUtc DESC);

CREATE TABLE docs.IngestEvents
(
    Id          BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_IngestEvents PRIMARY KEY,
    RunId       BIGINT         NULL,
    KbKey       NVARCHAR(60)   NOT NULL,
    DocumentId  BIGINT         NULL,
    Level       NVARCHAR(10)   NOT NULL,  -- Info, Warning, Error
    EventType   NVARCHAR(60)   NOT NULL,
    Message     NVARCHAR(2000) NOT NULL,
    Detail      NVARCHAR(MAX)  NULL,
    HttpStatus  INT            NULL,
    RequestId   NVARCHAR(200)  NULL,
    CreatedUtc  DATETIME2      NOT NULL CONSTRAINT DF_IngestEvents_CreatedUtc DEFAULT (SYSUTCDATETIME())
);

CREATE INDEX IX_IngestEvents_Run ON docs.IngestEvents (RunId);
CREATE INDEX IX_IngestEvents_Document ON docs.IngestEvents (DocumentId, CreatedUtc DESC);
CREATE INDEX IX_IngestEvents_Created ON docs.IngestEvents (CreatedUtc);

-- One row per question asked. TurnId is shown to the user and written to the log file as CorrelationId.
CREATE TABLE docs.QueryTurns
(
    TurnId             UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_QueryTurns PRIMARY KEY NONCLUSTERED,
    ConversationId     INT              NULL,
    KbKey              NVARCHAR(60)     NOT NULL,
    UserEmail          NVARCHAR(320)    NOT NULL,
    Client             NVARCHAR(40)     NOT NULL,  -- extension, web, eval, replay
    ClientVersion      NVARCHAR(40)     NULL,
    Question           NVARCHAR(MAX)    NOT NULL,
    ProviderId         INT              NULL,
    ProviderName       NVARCHAR(150)    NULL,
    ModelName          NVARCHAR(150)    NULL,
    DirectiveId        INT              NULL,
    DirectiveVersion   INT              NULL,
    -- The conversation history and question exactly as sent at the start of the turn (system prompt is identified by DirectiveId/Version).
    MessagesJson       NVARCHAR(MAX)    NULL,
    StartedUtc         DATETIME2        NOT NULL,
    CompletedUtc       DATETIME2        NULL,
    LatencyMs          INT              NULL,
    Outcome            NVARCHAR(30)     NOT NULL,  -- Answered, NotFound, Clarifying, ValidatorReplaced, Error
    ErrorDetail        NVARCHAR(MAX)    NULL,
    FinalAnswer        NVARCHAR(MAX)    NULL,
    SourcesJson        NVARCHAR(MAX)    NULL,
    ModelCallCount     INT              NOT NULL CONSTRAINT DF_QueryTurns_ModelCalls DEFAULT (0),
    SearchCallCount    INT              NOT NULL CONSTRAINT DF_QueryTurns_SearchCalls DEFAULT (0),
    InputTokens        INT              NOT NULL CONSTRAINT DF_QueryTurns_InputTokens DEFAULT (0),
    OutputTokens       INT              NOT NULL CONSTRAINT DF_QueryTurns_OutputTokens DEFAULT (0),
    EmbeddingTokens    INT              NOT NULL CONSTRAINT DF_QueryTurns_EmbeddingTokens DEFAULT (0),
    CostUsd            DECIMAL(12, 6)   NOT NULL CONSTRAINT DF_QueryTurns_Cost DEFAULT (0),
    Feedback           SMALLINT         NULL,      -- 1 = helpful, -1 = not helpful
    FeedbackComment    NVARCHAR(2000)   NULL,
    FeedbackUtc        DATETIME2        NULL,
    TriageCause        NVARCHAR(20)     NULL,      -- NotIndexed, NotRetrieved, ModelError, ValidatorError, Correct, Other
    TriageNotes        NVARCHAR(2000)   NULL,
    TriagedBy          NVARCHAR(320)    NULL,
    TriagedUtc         DATETIME2        NULL,
    ReplayOfTurnId     UNIQUEIDENTIFIER NULL
);

CREATE CLUSTERED INDEX CX_QueryTurns_Started ON docs.QueryTurns (StartedUtc);
CREATE INDEX IX_QueryTurns_Kb_Outcome ON docs.QueryTurns (KbKey, Outcome, StartedUtc DESC);
CREATE INDEX IX_QueryTurns_User ON docs.QueryTurns (UserEmail, StartedUtc DESC);

-- One row per call to the language model inside a turn's tool-calling loop.
CREATE TABLE docs.QueryModelCalls
(
    Id                BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_QueryModelCalls PRIMARY KEY,
    TurnId            UNIQUEIDENTIFIER NOT NULL,
    Iteration         INT              NOT NULL,
    ProviderName      NVARCHAR(150)    NULL,
    ModelName         NVARCHAR(150)    NULL,
    InputTokens       INT              NULL,
    OutputTokens      INT              NULL,
    CachedInputTokens INT              NULL,
    CostUsd           DECIMAL(12, 6)   NULL,
    LatencyMs         INT              NOT NULL,
    FinishReason      NVARCHAR(40)     NULL,
    HttpStatus        INT              NULL,
    RequestId         NVARCHAR(200)    NULL,
    ResponseId        NVARCHAR(200)    NULL,
    -- The model's output for this step: its text and the tool calls it asked for.
    OutputJson        NVARCHAR(MAX)    NULL,
    Error             NVARCHAR(MAX)    NULL,
    CreatedUtc        DATETIME2        NOT NULL CONSTRAINT DF_QueryModelCalls_CreatedUtc DEFAULT (SYSUTCDATETIME())
);

CREATE INDEX IX_QueryModelCalls_Turn ON docs.QueryModelCalls (TurnId, Iteration);

-- One row per search the model ran. ResultsJson holds the top results (not only those given to the model) with their scores.
CREATE TABLE docs.QueryRetrievals
(
    Id                BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_QueryRetrievals PRIMARY KEY,
    TurnId            UNIQUEIDENTIFIER NOT NULL,
    Sequence          INT              NOT NULL,
    QueryText         NVARCHAR(2000)   NOT NULL,
    ModelNumberFilter NVARCHAR(200)    NULL,
    KbKey             NVARCHAR(60)     NOT NULL,
    SearchMode        NVARCHAR(40)     NOT NULL,
    LatencyMs         INT              NOT NULL,
    EmbeddingTokens   INT              NULL,
    ResultCount       INT              NOT NULL,
    ResultsJson       NVARCHAR(MAX)    NOT NULL,
    Error             NVARCHAR(MAX)    NULL,
    CreatedUtc        DATETIME2        NOT NULL CONSTRAINT DF_QueryRetrievals_CreatedUtc DEFAULT (SYSUTCDATETIME())
);

CREATE INDEX IX_QueryRetrievals_Turn ON docs.QueryRetrievals (TurnId, Sequence);

-- What the citation check did to the model's answer.
CREATE TABLE docs.QueryValidation
(
    TurnId             UNIQUEIDENTIFIER NOT NULL CONSTRAINT PK_QueryValidation PRIMARY KEY,
    RawAnswer          NVARCHAR(MAX)    NULL,
    Classification     NVARCHAR(30)     NOT NULL,
    CitationsFoundJson NVARCHAR(MAX)    NULL,
    CitationsRemovedJson NVARCHAR(MAX)  NULL,
    Replaced           BIT              NOT NULL,
    ReplacedReason     NVARCHAR(400)    NULL,
    CreatedUtc         DATETIME2        NOT NULL CONSTRAINT DF_QueryValidation_CreatedUtc DEFAULT (SYSUTCDATETIME())
);

GO

-- The first knowledge base. Disabled until an administrator enables it, after the SharePoint, extraction,
-- embedding and search resources are configured.
IF NOT EXISTS (SELECT 1 FROM dbo.ToolDefinitions WHERE ToolKey = N'DocsChat:Controls')
    INSERT INTO dbo.ToolDefinitions (ToolKey, DisplayName, Description, IsEnabled, AccessMode, CreatedUtc, UpdatedUtc)
    VALUES (N'DocsChat:Controls', N'Document Q&A: Controls Manuals',
            N'Answers questions from the Controls Engineers SharePoint manuals, citing the documents it used. Grant users access here.',
            0, N'RequiresApproval', SYSUTCDATETIME(), SYSUTCDATETIME());

INSERT INTO docs.KnowledgeBases (KbKey, DisplayName, Description, ToolKey, SiteUrl, LibraryName, FolderPath, FileExtensions, IsEnabled)
VALUES (N'controls', N'Controls Manuals',
        N'Product data sheets and user guides for controls products.',
        N'DocsChat:Controls',
        N'https://kochair.sharepoint.com/sites/ControlsEngineers', N'Documents', N'Controls Manuals', N'.pdf', 0);

INSERT INTO docs.SyncState (KbKey) VALUES (N'controls');
