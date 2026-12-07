# FileZilla Engine API — Interface Contract for Replacement Engine

## Overview

The UI communicates with the engine through one class: `CFileZillaEngine`.
- **UI → Engine:** `Execute(CCommand&)` and `SetAsyncRequestReply()`
- **Engine → UI:** Callback signal + `GetNextNotification()` polling

## Commands (UI → Engine)

| Command | Class | Key Parameters |
|---------|-------|----------------|
| connect | CConnectCommand | CServer (host, port, protocol), Credentials (user, pass, keyfile), retry flag |
| disconnect | CDisconnectCommand | (none) |
| list | CListCommand | CServerPath, subDir, flags (REFRESH, AVOID, FALLBACK_CURRENT, LINK, CLEARCACHE) |
| transfer | CFileTransferCommand | reader/writer factory, remotePath, remoteFile, transfer_flags (download/upload, ascii, fsync) |
| del | CDeleteCommand | CServerPath, vector of filenames |
| removedir | CRemoveDirCommand | CServerPath (parent), subDir name |
| mkdir | CMkdirCommand | CServerPath (full path to create) |
| rename | CRenameCommand | fromPath+fromFile, toPath+toFile |
| chmod | CChmodCommand | path, file, permission string |
| raw | CRawCommand | raw command string (FTP only) |

## Notifications (Engine → UI)

| ID | Class | Data | Action Required |
|----|-------|------|-----------------|
| nId_logmsg | CLogmsgNotification | msg, time, severity | Display in log panel |
| nId_operation | COperationNotification | replyCode, commandId | Terminal — command is done |
| nId_listing | CDirectoryListingNotification | path, primary, failed | Call CacheLookup() to get data |
| nId_transferstatus | CTransferStatusNotification | totalSize, currentOffset, startOffset, started | Update progress bar |
| nId_asyncrequest | CAsyncRequestNotification | (varies by subtype) | MUST reply via SetAsyncRequestReply() |
| nId_sftp_encryption | CSftpEncryptionNotification | algorithms, fingerprint | Info only |
| nId_local_dir_created | CLocalDirCreatedNotification | dir path | Refresh local view |
| nId_serverchange | ServerChangeNotification | newServer | Update connection info |
| nId_persistent_state | PersistentStateNotification | opaque state blob | Save for resume |

## Async Requests (engine blocks until replied)

| Request ID | Class | When | UI Must Provide |
|------------|-------|------|-----------------|
| reqId_fileexists | CFileExistsNotification | Target file exists | overwriteAction (overwrite/resume/skip/rename) |
| reqId_certificate | CCertificateNotification | TLS handshake | trusted_ (bool) |
| reqId_hostkey | CHostKeyNotification | SFTP first connect | trust_ (bool) |
| reqId_insecure_connection | CInsecureConnectionNotification | Plaintext protocol | allow_ (bool) |
| reqId_password | PasswordRequest | Password needed | password_ (optional wstring) |
| reqId_interactiveLogin | CInteractiveLoginNotification | Keyboard-interactive | responses_ (vector string) |
| reqId_keyfile_password | KeyfilePasswordRequest | Encrypted key file | password_ (optional string) |

## Reply Codes (bitmask)

| Code | Hex | Meaning |
|------|-----|---------|
| FZ_REPLY_OK | 0x0000 | Success |
| FZ_REPLY_WOULDBLOCK | 0x0001 | Async — wait for COperationNotification |
| FZ_REPLY_ERROR | 0x0002 | Generic error |
| FZ_REPLY_CANCELED | 0x000A | User canceled |
| FZ_REPLY_NOTCONNECTED | 0x0022 | Need connection first |
| FZ_REPLY_DISCONNECTED | 0x0040 | Server dropped |
| FZ_REPLY_BUSY | 0x0102 | Engine processing another command |
| FZ_REPLY_PASSWORDFAILED | 0x0400 | Auth failed |
| FZ_REPLY_TIMEOUT | 0x0802 | Timed out |

## Key Design Rules for Replacement

1. **Execute() returns WOULDBLOCK immediately.** COperationNotification arrives later with final result.
2. **Listing data is NOT in the notification.** Populate the directory cache BEFORE emitting CDirectoryListingNotification. UI calls CacheLookup() to retrieve it.
3. **Async requests block the engine.** No further processing until SetAsyncRequestReply() is called.
4. **Notification callback is a signal only.** It carries no data. UI polls GetNextNotification() until nullptr.
5. **Two engine pools exist:** browse-pane (1 per tab) and transfer-queue (N engines). Same API, both must work.
6. **Command queue auto-reconnects.** If a non-connect command gets DISCONNECTED, the queue prepends a CConnectCommand automatically.
