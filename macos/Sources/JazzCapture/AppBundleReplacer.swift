import Foundation

/// Replaces a running `.app` bundle and restores the previous copy if the swap fails.
enum AppBundleReplacer {
    static func backupURL(for currentApp: URL) -> URL {
        currentApp.appendingPathExtension("jazz-update-backup")
    }

    /// If a previous swap died after moving the live app aside, put that copy back.
    static func restoreIfNeeded(currentApp: URL, fileManager: FileManager = .default) {
        let backup = backupURL(for: currentApp)
        guard fileManager.fileExists(atPath: backup.path) else { return }
        if fileManager.fileExists(atPath: currentApp.path) {
            try? fileManager.removeItem(at: backup)
            return
        }
        try? fileManager.moveItem(at: backup, to: currentApp)
    }

    /// Move `currentApp` to the backup path, copy `newApp` into place, then drop the backup.
    /// Any failure after the live app moved restores that backup.
    static func replace(
        currentApp: URL, with newApp: URL, fileManager: FileManager = .default
    ) throws {
        restoreIfNeeded(currentApp: currentApp, fileManager: fileManager)
        let backup = backupURL(for: currentApp)
        if fileManager.fileExists(atPath: backup.path) {
            try fileManager.removeItem(at: backup)
        }
        let hadCurrent = fileManager.fileExists(atPath: currentApp.path)
        if hadCurrent {
            try fileManager.moveItem(at: currentApp, to: backup)
        }
        do {
            try fileManager.copyItem(at: newApp, to: currentApp)
        } catch {
            if fileManager.fileExists(atPath: currentApp.path) {
                try? fileManager.removeItem(at: currentApp)
            }
            if hadCurrent, fileManager.fileExists(atPath: backup.path) {
                try? fileManager.moveItem(at: backup, to: currentApp)
            }
            throw error
        }
        if hadCurrent {
            try? fileManager.removeItem(at: backup)
        }
    }
}
