# SAP BO UNV to UNX Data Source Migration Tool

This console application assists in migrating SAP BusinessObjects data sources from UNV (Universe) to UNX format.

## Overview

The tool performs the following steps:
1.  **Reads** the Excel mapping file (`DataSourceMapping.xlsx`) with "Source UNV ID" -> "Target UNX ID" pairs.
2.  **Authenticates** with the SAP BO 4.3 RESTful API.
3.  **Lists** the Web Intelligence documents (optionally only under `SourceFolderId` / `SourceFolderIds`).
4.  **Processes each document on its own**: open -> read data providers -> if a data provider uses a mapped UNV, apply the mapping plan -> save -> close.
    If any data provider of a document cannot be converted, the document is closed without saving (state `Unused`) so no half-converted report is saved. Documents are always closed with state `Unused`.
    With `"VerifyAfterSave": true` the saved documents are read again in a new session after each batch, and documents still on the old UNV are reported as `NotPersisted`.
5.  **Writes a report** (`MigrationReport_<timestamp>.csv` in `OutputDirectory`) listing converted, failed and unreadable documents.

Documents are processed in batches of `BatchSize`, `MaxParallelism` at a time, and the session is refreshed between batches. At no point are more than `MaxParallelism` documents open on the WebI Processing Server.

Re-running the tool is safe: documents that were already converted no longer use a mapped UNV and are skipped.

## Prerequisites
- .NET 8.0 SDK or later
- SAP BusinessObjects 4.3 RESTful Web Services access
- Valid SAP BO credentials

## Setup

1. **Configure Settings**:
   Open `appsettings.json` and update the `SapBo` section with your server details:
   ```json
   "SapBo": {
     "BaseUrl": "http://your-server:6405/biprws/",
     "UserName": "Administrator",
     "Password": "Password123",
     "AuthType": "secEnterprise",
     "MaxParallelism": 2,
     "BatchSize": 50,
     "RefreshSessionAfterEachBatch": true,
     "RequestTimeoutSeconds": 300,
     "CmsQueryPageSize": 200
   }
   ```
   - `MaxParallelism`: how many documents are processed at the same time. Each one is an open WebI document on the server while it is converted - keep it at 2-3 on a small server.
   - `BatchSize`: documents per batch.
   - `RefreshSessionAfterEachBatch`: log off and on again after each batch (when nothing is in flight).
   - `RequestTimeoutSeconds`: per-request HTTP timeout. Applying a mapping plan on a large report can take minutes. Timed-out POSTs are not resent, so the server is not asked to do the same heavy work twice.
   - `CmsQueryPageSize`: page size used when listing documents via `/v1/cmsquery` (SAP BO otherwise returns only 50 results per call).

   Only HTTP 401 is treated as an expired session (re-logon, logging off the old session first). HTTP 403 is a permission error on a single object and is reported as a failure for that document.

   Optionally, restrict the scan to one CMS folder (and everything under it) via the `Application` section:
   ```json
   "Application": {
     "OutputDirectory": ".",
     "MappingFileName": "DataSourceMapping.xlsx",
     "SourceFolderId": 12345
   }
   ```
   Set `"DryRun": true` in the `Application` section to only analyse the documents, without changing anything. Run it before a migration to see what would be converted, and again afterwards as a check. The result is written to `CheckReport_<timestamp>.csv`: `AlreadyConverted` (on a target UNX), `WouldConvert` (still on the UNV, including partly converted documents), `OtherSource` (no data provider uses an ID from the Excel file) and `Error` (could not be read). The `CustomSql` column names the data providers that use a custom SQL script (`YES`) and those whose query plan could not be read, e.g. because of context prompts (`UNKNOWN`); such scripts were written for the UNV and must be checked by hand after the conversion. Sources missing from the Excel file are listed with ID, type (UNV/UNX) and name, both per document and once each in the log.

   `SourceFolderId` is the folder's `SI_ID` (find it in the CMC, or via the folder's URL/properties). It's translated into an `SI_ANCESTOR = <id>` condition in the CMS query, which matches documents anywhere under that folder, not just direct children.

   To scan several folders in one run, list them in `SourceFolderIds`, e.g. `"SourceFolderIds": [ 12345, 67890 ]`. Both settings can be used together; a document found under more than one of the folders is processed once. The log shows the number of documents per folder. If neither setting has a value, the whole repository is scanned.

2. **Prepare Mapping File**:
   Ensure a file named `DataSourceMapping.xlsx` is present in the application directory (or configured output directory).
   It must contain the following headers (case-insensitive):
   - `Source UNV ID`
   - `Target UNX ID`

3. **Build the Application**:
   ```bash
   dotnet build
   ```

## Usage

Run the application using:
```bash
dotnet run
```

The application will output the analysis of which documents match your provided mappings.

## Troubleshooting: WSR error codes

These come from the SAP BO RESTful Web Services (Semantic Layer / "raylight") API, not from this tool's own logic. The tool now logs the exact HTTP status and response body from SAP when a call fails, so check the console/log file for the specific message text.

- **WSR 00101** - "The modification operation of the source failed. Please check the relevance of mappings and try again." This is SAP rejecting the auto-generated mapping plan returned by the `dataproviders/mappings` GET call before it's re-applied via POST - typically caused by a data provider that can't be cleanly auto-mapped (free-hand SQL, prompts with a list of values, or objects that don't exist in the target UNX). The tool now retries a failed group of data providers **one at a time** so a single bad data provider doesn't block the others in the same document, and the log clearly names the data provider ID that failed - use that to inspect the mapping in the Information Design Tool / CMC.
- **WSR 00440**: not documented in SAP's public KB at the time of writing. Check the response body the tool now logs alongside the status code for the SAP-provided message text, and correlate with the timing - if it consistently appears after a long idle period or deep into a long run, it likely indicates the session token had expired; the reactive re-logon added in this update should resolve that class of failure.

If either error appears on documents that are known to be valid, re-run just those documents after checking their data source manually in the CMC/IDT - some universes need the LOV/prompt objects to already exist in the target UNX before an automatic mapping can succeed.

### "Rule not respected(Argument, "targetDatasourceId" must not be null)"

This means the `Target UNX ID` value sent to SAP for the `targetDataSourceId` parameter didn't reach the server intact. Two causes are now handled:

1. **Missing mapping**: the matched Excel row had an empty `Target UNX ID` cell. The tool now checks for this explicitly and logs `Target UNX ID is empty for Document ... Check the Excel mapping file...` instead of sending a broken request - fix the Excel row for that Source UNV ID.
2. **Unescaped special characters**: SAP CUIDs (the long IDs used for `Target UNX ID`) commonly contain `+`, `/`, and `=` characters, which are not safe inside a raw URL query string - they can be silently dropped or misinterpreted by the server's query parser. The tool now URL-encodes both `originDataProviderIds` and `targetDataSourceId` before building the request. If you were hitting this error with a Target UNX ID that *did* have a value in Excel, this was almost certainly the cause.

### WSR 00999 / RWI 00239 - "The maximum connection limit has been reached"

Every call to `raylight/v1/documents/{id}/...` (listing data providers, fetching/applying a mapping plan, saving, copying) opens a Web Intelligence Processing Server session for that document. That session stays open - consuming one of the server's limited connection slots - until it's explicitly released with `DELETE raylight/v1/documents/{id}`. The tool previously never sent that DELETE, so a full repository scan (or a run over many documents) would accumulate open sessions until the server refused new ones with this error.

The tool now closes each document's session as soon as it's done with it: right after reading its data providers during the scan, right after a backup copy is created, and right after a document's data source updates are saved. This close is implemented as a `PUT` with an empty body to `raylight/v1/documents/{id}`, per the WebI RESTful SDK's Life Cycle Management API - **not** `DELETE`, which is not a supported method on this resource and, in an earlier revision of this fix, appears to have been routed to the server's generic delete handler and removed the CMS document instead of just closing its session. If you ran that revision and are now seeing `"The resource of type 'Document' with identifier '...' does not exist"` on documents you know are valid, check the CMC/BI Launch Pad (and the tool's own `_Backup_...` copies, if Phase 1 completed before the failure) to confirm whether those documents were actually deleted.

Closing a session can occasionally hit a transient connection error - most often a burst of near-simultaneous requests all opening new connections at once right at the start of a parallel batch (governed by `MaxParallelism`). The tool now retries this specific call once after a short pause, and if it still fails, logs a single line prefixed `[Non-critical]` instead of a raw HTTP exception - the document's data was already read/updated successfully at that point, and its session will simply be freed later by the server's own idle timeout. Lowering `MaxParallelism` would reduce how often this appears, but it also makes scanning proportionally slower (the scan is latency-bound, not CPU-bound, so parallelism is roughly a direct speed multiplier) - not recommended just to silence an already-harmless warning.

If you still see the connection-limit error after this fix:
- Check the WebI Processing Server's `Maximum Connections` setting in the CMC (Servers > your WIPS) - it may be set low for your document volume.
- Lower `MaxParallelism` in `appsettings.json` so fewer documents are open at once during the scan.
- Sessions from a *previous* run that crashed before this fix may still be lingering on the server; they'll clear on their own after the WIPS idle timeout, or can be recycled by restarting the WebI Processing Server in the CMC.

## Web front end

`Web/` contains an ASP.NET Core front end (IIS, Windows authentication, AD group access) that runs the same migration code from the browser: folder selection, dry run / conversion, live progress with stop, run history with reports, and mapping file upload with validation. See [Web/README.md](Web/README.md) for installation (Turkish). The console application keeps working unchanged.
