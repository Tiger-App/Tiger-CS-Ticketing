/*
  Diagnose_TigerCS_PROD_GenesysMissingHandlers_ReadOnly.sql
  READ-ONLY. Only SELECTs; all working data lives in TABLE VARIABLES (tempdb/memory). READ UNCOMMITTED, no write, no lock for update. Safe on Production.
  NOT EXECUTED by Claude.

  WHY.  Live Chat has carried the agent's E-MAIL (not the Genesys User ID) in agentId, routing.agentId and the HumanAgent transcript senderId. Before the identity
        fix those ids resolved to nobody, so TicketInteractionHandlers (the "who handled this conversation" rows behind the Activity Timeline and the employee
        reports) stayed empty, and on a Closed ticket no handler was recorded at all (PR #288).

  WHAT IT FINDS.  For every NON-PHONE interaction it reads the agent evidence Genesys really sent:
        GenesysAgentId                                  (the inquiry / routing agent id stored on the interaction)
        HumanAgent transcript SenderId                  (TicketInteractionMessages.Sender = 2)
      and applies EXACTLY the rule the application now applies (GenesysAgentResolutionAppService.ResolveSenderIdAsync):
        1. the value is a GUID that equals AspNetUsers.GenesysUserId  -> that user (already handled by the old code);
        2. else, the value is a bare e-mail that equals AspNetUsers.NormalizedEmail or GenesysEmail of EXACTLY ONE account, and that account is an active
           employee (Employees.DeactivatedAtUtc IS NULL), not locked out, holds the CS Agent role, and is not in @ServiceIdentity -> that user.
      An e-mail shared by two or more accounts is AMBIGUOUS and is never resolved. Phone interactions are excluded (a call's agent id stays GUID-only).
      Nothing is guessed: display names, partial addresses and "similar" ids are never consulted.

  RESULT SETS
    1. Environment / settings          2. Agent mapping health (every CS Agent: GUID present, e-mail, duplicates)
    3. Summary by class                4. Evidence that WOULD get a handler row (the recovery script's exact plan)
    5. Ambiguous e-mail evidence       6. Evidence that resolves to nobody / an ineligible account (needs a data fix, not a recovery)
    7. Interactions whose HandledByUserId is NULL but a handler is resolvable (informational: this is NOT changed by recovery)
*/
SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ UNCOMMITTED;

DECLARE @CsAgentRoleName nvarchar(256) = N'CS Agent';
DECLARE @ClosedStatus int = 6;                  -- TicketStatus.Closed (verify against the enum before running)
DECLARE @OnlyClosedAfterUtc datetime2 = NULL;   -- optional: only interactions created on/after this instant
DECLARE @ServiceIdentity TABLE (EmployeeId uniqueidentifier PRIMARY KEY);  -- Authorization:ServiceIdentity:EmployeeIds (one INSERT per id) - leave empty if none
-- INSERT INTO @ServiceIdentity VALUES ('00000000-0000-0000-0000-000000000000');

IF OBJECT_ID(N'dbo.TicketInteractionHandlers', N'U') IS NULL OR OBJECT_ID(N'dbo.TicketInteractionMessages', N'U') IS NULL OR OBJECT_ID(N'dbo.AspNetUsers', N'U') IS NULL
    THROW 50400, 'ABORTED: expected tables are missing - wrong database?', 1;

-- ---------------------------------------------------------------------------------------------
-- 1. Eligible accounts, per e-mail (NormalizedEmail and GenesysEmail both count, exactly like FindByEmailAsync)
-- ---------------------------------------------------------------------------------------------
DECLARE @EmailAccount TABLE (EmailUpper nvarchar(256) NOT NULL, UserId uniqueidentifier NOT NULL, PRIMARY KEY (EmailUpper, UserId));
INSERT INTO @EmailAccount (EmailUpper, UserId)
SELECT DISTINCT x.EmailUpper, x.UserId
FROM (SELECT UPPER(u.NormalizedEmail) AS EmailUpper, u.Id AS UserId FROM dbo.AspNetUsers u WHERE u.NormalizedEmail IS NOT NULL
      UNION
      SELECT UPPER(u.GenesysEmail), u.Id FROM dbo.AspNetUsers u WHERE u.GenesysEmail IS NOT NULL AND LTRIM(RTRIM(u.GenesysEmail)) <> N'') x;

DECLARE @Eligible TABLE (UserId uniqueidentifier PRIMARY KEY, GenesysUserId nvarchar(64) NULL, Email nvarchar(256) NULL, DisplayName nvarchar(200) NULL);
INSERT INTO @Eligible (UserId, GenesysUserId, Email, DisplayName)
SELECT u.Id, u.GenesysUserId, COALESCE(u.GenesysEmail, u.Email), e.DisplayName
FROM dbo.AspNetUsers u
JOIN dbo.Employees e ON e.EmployeeId = u.Id AND e.DeactivatedAtUtc IS NULL
WHERE (u.LockoutEnd IS NULL OR u.LockoutEnd <= SYSDATETIMEOFFSET())
  AND EXISTS (SELECT 1 FROM dbo.AspNetUserRoles ur JOIN dbo.AspNetRoles r ON r.Id = ur.RoleId WHERE ur.UserId = u.Id AND r.Name = @CsAgentRoleName)
  AND NOT EXISTS (SELECT 1 FROM @ServiceIdentity s WHERE s.EmployeeId = u.Id);

-- ---------------------------------------------------------------------------------------------
-- 2. Evidence: every non-phone agent id Genesys sent (distinct per interaction + value)
-- ---------------------------------------------------------------------------------------------
DECLARE @Evidence TABLE (
    TicketInteractionId bigint NOT NULL, TicketId bigint NOT NULL, ChannelId tinyint NOT NULL, GenesysConversationId nvarchar(64) NULL,
    TicketStatus int NULL, RawId nvarchar(64) NOT NULL, EvidenceKind nvarchar(20) NOT NULL, HandlerSource tinyint NOT NULL,
    FirstSeenAtUtc datetime2 NULL, PRIMARY KEY (TicketInteractionId, RawId));

INSERT INTO @Evidence
SELECT i.TicketInteractionId, i.TicketId, i.ChannelId, i.GenesysConversationId, t.TicketStatus, LTRIM(RTRIM(i.GenesysAgentId)), N'GenesysAgentId', 2, i.CreatedAtUtc
FROM dbo.TicketInteractions i JOIN dbo.Tickets t ON t.TicketId = i.TicketId
WHERE i.ChannelId <> 1 AND i.GenesysAgentId IS NOT NULL AND LTRIM(RTRIM(i.GenesysAgentId)) <> N''
  AND (@OnlyClosedAfterUtc IS NULL OR i.CreatedAtUtc >= @OnlyClosedAfterUtc);

INSERT INTO @Evidence
SELECT m.TicketInteractionId, i.TicketId, i.ChannelId, i.GenesysConversationId, t.TicketStatus, LTRIM(RTRIM(m.SenderId)), N'TranscriptSender', 5, MIN(m.SentAtUtc)
FROM dbo.TicketInteractionMessages m
JOIN dbo.TicketInteractions i ON i.TicketInteractionId = m.TicketInteractionId
JOIN dbo.Tickets t ON t.TicketId = i.TicketId
WHERE m.Sender = 2 AND i.ChannelId <> 1 AND m.SenderId IS NOT NULL AND LTRIM(RTRIM(m.SenderId)) <> N''
  AND (@OnlyClosedAfterUtc IS NULL OR i.CreatedAtUtc >= @OnlyClosedAfterUtc)
  AND NOT EXISTS (SELECT 1 FROM @Evidence ev WHERE ev.TicketInteractionId = m.TicketInteractionId AND ev.RawId = LTRIM(RTRIM(m.SenderId)))
GROUP BY m.TicketInteractionId, i.TicketId, i.ChannelId, i.GenesysConversationId, t.TicketStatus, LTRIM(RTRIM(m.SenderId));

-- ---------------------------------------------------------------------------------------------
-- 3. Classify every piece of evidence
-- ---------------------------------------------------------------------------------------------
DECLARE @Classified TABLE (
    TicketInteractionId bigint, TicketId bigint, ChannelId tinyint, GenesysConversationId nvarchar(64), TicketStatus int, RawId nvarchar(64),
    EvidenceKind nvarchar(20), HandlerSource tinyint, FirstSeenAtUtc datetime2,
    Class nvarchar(30), ResolvedUserId uniqueidentifier NULL, CanonicalGenesysUserId nvarchar(64) NULL, AccountCount int, HandlerRowExists bit);

INSERT INTO @Classified
SELECT ev.TicketInteractionId, ev.TicketId, ev.ChannelId, ev.GenesysConversationId, ev.TicketStatus, ev.RawId, ev.EvidenceKind, ev.HandlerSource, ev.FirstSeenAtUtc,
    CASE
        WHEN g.Id IS NOT NULL AND el.UserId IS NOT NULL THEN N'RESOLVABLE_BY_GUID'
        WHEN g.Id IS NOT NULL THEN N'GUID_ACCOUNT_INELIGIBLE'
        WHEN ev.RawId NOT LIKE N'%_@_%._%' OR ev.RawId LIKE N'% %' THEN N'NOT_AN_EMAIL_NOT_MAPPED'
        WHEN ISNULL(c.AccountCount, 0) = 0 THEN N'EMAIL_NOT_MAPPED'
        WHEN c.AccountCount > 1 THEN N'AMBIGUOUS_EMAIL'
        WHEN el2.UserId IS NULL THEN N'EMAIL_ACCOUNT_INELIGIBLE'
        ELSE N'RESOLVABLE_BY_EMAIL'
    END,
    CASE WHEN g.Id IS NOT NULL AND el.UserId IS NOT NULL THEN g.Id
         WHEN g.Id IS NULL AND c.AccountCount = 1 AND el2.UserId IS NOT NULL THEN c.OnlyUserId END,
    CASE WHEN g.Id IS NOT NULL AND el.UserId IS NOT NULL THEN el.GenesysUserId
         WHEN g.Id IS NULL AND c.AccountCount = 1 AND el2.UserId IS NOT NULL THEN COALESCE(NULLIF(el2.GenesysUserId, N''), ev.RawId) END,
    ISNULL(c.AccountCount, 0),
    CASE WHEN EXISTS (SELECT 1 FROM dbo.TicketInteractionHandlers h WHERE h.TicketInteractionId = ev.TicketInteractionId
                      AND h.HandledByUserId = COALESCE(CASE WHEN g.Id IS NOT NULL THEN g.Id END, c.OnlyUserId)) THEN 1 ELSE 0 END
FROM @Evidence ev
LEFT JOIN dbo.AspNetUsers g ON g.GenesysUserId = ev.RawId
LEFT JOIN @Eligible el ON el.UserId = g.Id
OUTER APPLY (SELECT COUNT(DISTINCT a.UserId) AS AccountCount, MIN(a.UserId) AS OnlyUserId FROM @EmailAccount a WHERE a.EmailUpper = UPPER(ev.RawId)) c
LEFT JOIN @Eligible el2 ON el2.UserId = c.OnlyUserId AND c.AccountCount = 1;

-- 1. environment / settings
SELECT DB_NAME() AS DatabaseName, @@SERVERNAME AS ServerName, SYSUTCDATETIME() AS RunAtUtc,
       (SELECT COUNT(*) FROM @Evidence) AS EvidenceRows, (SELECT COUNT(*) FROM @Eligible) AS EligibleCsAgents,
       N'Application setting Genesys:AllowEmailSenderIdFallback must be true (the default) for the application to apply the same rule going forward.' AS Note;

-- 2. mapping health of every CS Agent
SELECT u.Id AS UserId, e.DisplayName, u.Email, u.GenesysEmail, u.GenesysUserId,
       CASE WHEN e.DeactivatedAtUtc IS NOT NULL THEN N'DEACTIVATED' WHEN u.LockoutEnd > SYSDATETIMEOFFSET() THEN N'LOCKED_OUT' ELSE N'ACTIVE' END AS AccountState,
       CASE WHEN u.GenesysUserId IS NULL OR u.GenesysUserId = N'' THEN N'MISSING_GUID' ELSE N'OK' END AS GuidState,
       (SELECT COUNT(DISTINCT a2.UserId) FROM @EmailAccount a2 WHERE a2.EmailUpper IN (UPPER(u.NormalizedEmail), UPPER(u.GenesysEmail))) AS AccountsSharingAnEmail
FROM dbo.AspNetUsers u
JOIN dbo.Employees e ON e.EmployeeId = u.Id
WHERE EXISTS (SELECT 1 FROM dbo.AspNetUserRoles ur JOIN dbo.AspNetRoles r ON r.Id = ur.RoleId WHERE ur.UserId = u.Id AND r.Name = @CsAgentRoleName)
ORDER BY e.DisplayName;

-- 3. summary
SELECT Class, COUNT(*) AS EvidenceRows, COUNT(DISTINCT TicketInteractionId) AS Interactions,
       SUM(CASE WHEN HandlerRowExists = 1 THEN 1 ELSE 0 END) AS AlreadyHaveHandlerRow,
       SUM(CASE WHEN HandlerRowExists = 0 AND Class IN (N'RESOLVABLE_BY_GUID', N'RESOLVABLE_BY_EMAIL') THEN 1 ELSE 0 END) AS MissingHandlerRow,
       SUM(CASE WHEN TicketStatus = @ClosedStatus THEN 1 ELSE 0 END) AS OnClosedTickets
FROM @Classified GROUP BY Class ORDER BY Class;

-- 4. the recovery plan (identical selection to Recover_TigerCS_PROD_GenesysMissingHandlers.sql)
SELECT c.TicketId, c.TicketInteractionId, c.GenesysConversationId, c.ChannelId, c.TicketStatus, c.EvidenceKind, c.RawId AS EvidenceValue, c.Class,
       c.ResolvedUserId, el.DisplayName AS ResolvedTo, c.CanonicalGenesysUserId, c.HandlerSource AS ProposedSource
FROM @Classified c JOIN @Eligible el ON el.UserId = c.ResolvedUserId
WHERE c.Class IN (N'RESOLVABLE_BY_GUID', N'RESOLVABLE_BY_EMAIL') AND c.HandlerRowExists = 0
ORDER BY c.TicketId, c.TicketInteractionId;

-- 5. ambiguous e-mail: never resolved, never recovered
SELECT c.TicketId, c.TicketInteractionId, c.EvidenceKind, c.RawId AS EvidenceValue, c.AccountCount AS AccountsCarryingThisEmail
FROM @Classified c WHERE c.Class = N'AMBIGUOUS_EMAIL' ORDER BY c.RawId, c.TicketId;

-- 6. resolves to nobody / ineligible account: fix the mapping (Admin > Users), then re-run this diagnostic
SELECT c.Class, c.RawId AS EvidenceValue, c.EvidenceKind, COUNT(*) AS EvidenceRows, COUNT(DISTINCT c.TicketInteractionId) AS Interactions
FROM @Classified c
WHERE c.Class IN (N'EMAIL_NOT_MAPPED', N'EMAIL_ACCOUNT_INELIGIBLE', N'GUID_ACCOUNT_INELIGIBLE', N'NOT_AN_EMAIL_NOT_MAPPED')
GROUP BY c.Class, c.RawId, c.EvidenceKind ORDER BY c.Class, Interactions DESC;

-- 7. informational: interaction-level owner still NULL although a handler is resolvable (recovery does NOT change HandledByUserId)
SELECT i.TicketId, i.TicketInteractionId, i.GenesysConversationId, i.HandledByUserId
FROM dbo.TicketInteractions i
WHERE i.HandledByUserId IS NULL AND i.ChannelId <> 1
  AND EXISTS (SELECT 1 FROM @Classified c WHERE c.TicketInteractionId = i.TicketInteractionId AND c.Class IN (N'RESOLVABLE_BY_GUID', N'RESOLVABLE_BY_EMAIL'))
ORDER BY i.TicketId;
