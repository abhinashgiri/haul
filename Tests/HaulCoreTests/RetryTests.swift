import Foundation
import Testing
@testable import HaulCore

/// Port of the Windows RetryPolicySortsErrors, with the Mac's error types.
struct RetryTests {
    struct FTPReply: RetryClassifiable {
        var code: Int
        var isRetryable: Bool? { RetryPolicy.isTemporaryFTPReply(code) }
    }

    @Test func retryPolicySortsErrors() {
        #expect(RetryPolicy.isRetryable(HaulError.network("reset")))
        #expect(RetryPolicy.isRetryable(HaulError.prematureEnd))
        #expect(RetryPolicy.isRetryable(HaulError.badStatus(503)))
        #expect(RetryPolicy.isRetryable(HaulError.badStatus(429)))
        #expect(RetryPolicy.isRetryable(URLError(.timedOut)))
        #expect(RetryPolicy.isRetryable(URLError(.cannotConnectToHost)))
        #expect(RetryPolicy.isRetryable(NSError(domain: NSURLErrorDomain, code: NSURLErrorNetworkConnectionLost)))
        #expect(RetryPolicy.isRetryable(POSIXError(.ECONNRESET)))
        #expect(RetryPolicy.isRetryable(FTPReply(code: 421)))          // FTP 4xx: temporary
        #expect(!RetryPolicy.isRetryable(FTPReply(code: 550), isFTP: true))
        #expect(!RetryPolicy.isRetryable(HaulError.badStatus(503), isFTP: true))
        #expect(!RetryPolicy.isRetryable(HaulError.badStatus(404)))
        #expect(!RetryPolicy.isRetryable(HaulError.badStatus(410)))
        #expect(!RetryPolicy.isRetryable(HaulError.badStatus(501)))
        #expect(!RetryPolicy.isRetryable(HaulError.io("No space left on device")))
        #expect(!RetryPolicy.isRetryable(HaulError.network("write failed: No space left on device")))
        #expect(!RetryPolicy.isRetryable(POSIXError(.ENOSPC)))
        #expect(!RetryPolicy.isRetryable(HaulError.tool("yt-dlp failed")))
        #expect(!RetryPolicy.isRetryable(HaulError.cancelled))
        #expect(!RetryPolicy.isRetryable(URLError(.badURL)))
        #expect(!RetryPolicy.isRetryable(CocoaError(.fileWriteOutOfSpace)))
        #expect(!RetryPolicy.isRetryable(nil))
        // The FTP client's own errors.
        #expect(RetryPolicy.isRetryable(FTPError.reply(421, "Too many users")))
        #expect(RetryPolicy.isRetryable(FTPError.reply(426, "Connection closed")))
        #expect(RetryPolicy.isRetryable(FTPError.timedOut))
        #expect(RetryPolicy.isRetryable(FTPError.network("FTP connection error: reset")))
        #expect(!RetryPolicy.isRetryable(FTPError.reply(550, "No such file")))
        #expect(!RetryPolicy.isRetryable(FTPError.reply(530, "Not logged in")))
        #expect(!RetryPolicy.isRetryable(FTPError.loginFailed("530 Login incorrect")))
        // What the engine passes on: permanent FTP errors stay FTPError, the rest become HaulError.network.
        #expect(!RetryPolicy.isRetryable(FTPProber.engineError(FTPError.reply(550, "No such file"))))
        #expect(FTPProber.engineError(FTPError.reply(550, "x")) as? FTPError == .reply(550, "x"))
        #expect(RetryPolicy.isRetryable(FTPProber.engineError(FTPError.reply(421, "busy"))))
        #expect(FTPProber.engineError(FTPError.timedOut) as? HaulError == .network("The FTP server did not answer in time."))
        #expect(RetryPolicy.wait(24.2) == "25 s")
        #expect(RetryPolicy.wait(125) == "2 min 5 s")
        #expect(RetryPolicy.wait(120) == "2 min")
        #expect(RetryPolicy.wait(5400) == "1 h 30 min")
        #expect(RetryPolicy.wait(-3) == "0 s")
    }
}
