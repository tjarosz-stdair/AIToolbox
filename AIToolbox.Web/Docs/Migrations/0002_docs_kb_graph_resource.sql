-- Document Q&A: each knowledge base names the SharePoint (Graph) app registration it syncs with.
-- Different knowledge bases can live in different Microsoft 365 tenants (kochair.com, stdair.com), each with its own
-- app registration, so the credential is chosen per knowledge base instead of "the one SharePoint resource".
-- Additive only: one nullable column. No foreign key to dbo.ExternalResources, so deleting a resource on
-- Admin > External Resources never fails; a knowledge base left pointing at a missing resource is reported by the
-- Document Q&A setup checklist and refuses to sync (it never falls back to another tenant's credential).

ALTER TABLE docs.KnowledgeBases ADD GraphResourceId INT NULL;

GO

-- If exactly one SharePoint (Graph) resource is configured, it is the one existing knowledge bases were already using.
UPDATE docs.KnowledgeBases
   SET GraphResourceId = (SELECT Id FROM dbo.ExternalResources WHERE ResourceType = N'SharePointGraph')
 WHERE GraphResourceId IS NULL
   AND (SELECT COUNT(*) FROM dbo.ExternalResources WHERE ResourceType = N'SharePointGraph') = 1;
