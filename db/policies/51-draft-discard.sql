-- Discarding a draft (docs/UC14.md, "Discarding a draft"): its author's "Discard draft". The row stays, for the audit
-- trail and so the desktop's draft sync hears of it, with none of its text, and never changes again. Invoker functions:
-- they act under the caller's row-level security and grants, so only the draft's author, with the patient on their
-- panel, can discard it (30-rls.sql), and the runtime role still has no DELETE on drafts (10-grants.sql).
-- The migration that adds discarded_at drops these on its way down, so reverting it leaves no rule that reads the column.
CREATE OR REPLACE FUNCTION ehr.guard_draft_discard() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path = pg_catalog, pg_temp
AS $$
BEGIN
    -- A draft is never written already discarded: its text is emptied only as a discard updates the row, so one inserted
    -- with the time set would be frozen and hidden with whatever text it was given.
    IF TG_OP = 'INSERT' THEN
        IF NEW.discarded_at IS NOT NULL THEN
            RAISE EXCEPTION 'A draft cannot be written already discarded' USING ERRCODE = '23514';
        END IF;
        RETURN NEW;
    END IF;
    -- A discarded draft is never edited, signed (signing advances its version) or brought back.
    IF OLD.discarded_at IS NOT NULL THEN
        RAISE EXCEPTION 'The draft is discarded and cannot be changed' USING ERRCODE = '23514';
    END IF;
    IF NEW.discarded_at IS NULL THEN
        RETURN NEW;
    END IF;
    -- Never while a dictation's review or one of its proposals still waits: the app settles those first, each with its
    -- own recorded decision (NoteReviews.DiscardDraftAsync), and an order or allergy a dictation proposed is decided by
    -- its clinician. A signed draft is refused by ehr.guard_clinical_draft, which runs after this.
    IF OLD.has_unreviewed_proposals
       OR EXISTS (SELECT 1 FROM ehr.ai_note_reviews r WHERE r.draft_id = OLD.id AND r.state IN ('recording', 'pending'))
       OR EXISTS (SELECT 1 FROM ehr.ai_field_proposals p JOIN ehr.ai_note_reviews r ON r.id = p.review_id
                  WHERE r.draft_id = OLD.id AND p.state = 'pending')
       OR EXISTS (SELECT 1 FROM ehr.ai_chart_proposals p JOIN ehr.ai_note_reviews r ON r.id = p.review_id
                  WHERE r.draft_id = OLD.id AND p.state = 'pending') THEN
        RAISE EXCEPTION 'A draft with a dictation review or proposal waiting cannot be discarded' USING ERRCODE = '23514';
    END IF;
    -- The time is the database's, and nothing of the text is kept.
    NEW.discarded_at := clock_timestamp();
    NEW.body := '';
    NEW.subjective := '';
    NEW.objective := '';
    NEW.assessment := '';
    NEW.plan := '';
    NEW.history := NULL;
    NEW.structured_version := NEW.version;
    NEW.note_template_code := NULL;
    NEW.has_unreviewed_proposals := false;
    RETURN NEW;
END
$$;
REVOKE ALL ON FUNCTION ehr.guard_draft_discard() FROM PUBLIC;
-- Named to run before clinical_drafts_guard: triggers of one kind run in name order.
CREATE OR REPLACE TRIGGER clinical_drafts_discard
    BEFORE INSERT OR UPDATE ON ehr.clinical_drafts
    FOR EACH ROW EXECUTE FUNCTION ehr.guard_draft_discard();

-- No dictation is started into a discarded draft. The draft's row is locked first, as every review change locks it
-- (55-ai-review.sql), so this and a discard of the same draft wait for each other.
CREATE OR REPLACE FUNCTION ehr.refuse_review_of_discarded_draft() RETURNS trigger
    LANGUAGE plpgsql
    SET search_path = pg_catalog, pg_temp
AS $$
DECLARE
    discarded timestamptz;
BEGIN
    SELECT d.discarded_at INTO discarded FROM ehr.clinical_drafts d WHERE d.id = NEW.draft_id FOR UPDATE;
    IF discarded IS NOT NULL THEN
        RAISE EXCEPTION 'The draft is discarded' USING ERRCODE = '23514';
    END IF;
    RETURN NEW;
END
$$;
REVOKE ALL ON FUNCTION ehr.refuse_review_of_discarded_draft() FROM PUBLIC;
CREATE OR REPLACE TRIGGER ai_note_reviews_discarded_draft
    BEFORE INSERT ON ehr.ai_note_reviews
    FOR EACH ROW EXECUTE FUNCTION ehr.refuse_review_of_discarded_draft();
