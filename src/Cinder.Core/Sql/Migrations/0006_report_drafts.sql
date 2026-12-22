-- The report being written for this case, so that closing Cinder does not lose it and one
-- case's text can never turn up in another's report. Working text, not evidence: it is not in
-- the custody log. What is exported is.
CREATE TABLE report_drafts (
    case_id     TEXT NOT NULL PRIMARY KEY REFERENCES cases(id),
    updated_utc TEXT NOT NULL,
    draft_json  TEXT NOT NULL
);
