-- A register grille on a boot: an item can be attached to another item (its parent), and then follows it. The attached item keeps its own type, finish, product and
-- review state, and takes its place on the drawing, its building types, its quantity multiple and whether it counts from the parent when it is read.
-- Additive only: two new columns (the second with a default), so existing rows and the previous release keep working.
ALTER TABLE ductwork.Entity ADD ParentEntityId BIGINT NULL CONSTRAINT FK_Entity_Parent REFERENCES ductwork.Entity (EntityId);
GO

ALTER TABLE ductwork.Entity ADD SizeFollowsParent BIT NOT NULL CONSTRAINT DF_Entity_SizeFollowsParent DEFAULT (0);
GO

-- Never its own parent. (No constraint ties "size follows the parent" to a parent being there: a purge clears parent links before deleting rows, and the code ignores the flag without one.)
ALTER TABLE ductwork.Entity ADD CONSTRAINT CK_Entity_Parent CHECK (ParentEntityId IS NULL OR ParentEntityId <> EntityId);
GO

CREATE INDEX IX_Entity_Parent ON ductwork.Entity (ParentEntityId) WHERE ParentEntityId IS NOT NULL;
GO
