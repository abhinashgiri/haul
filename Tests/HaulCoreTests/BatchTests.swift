import Foundation
import Testing
@testable import HaulCore

/// Port of the Windows BatchTests.
struct BatchTests {
    @Test func numbersKeepLeadingZeros() {
        let r = Batch.expand("https://x.test/file[001-100].zip")
        #expect(r.ok, "\(r.error ?? "")")
        #expect(r.urls.count == 100)
        #expect(r.urls[0] == "https://x.test/file001.zip")
        #expect(r.urls[9] == "https://x.test/file010.zip")
        #expect(r.urls.last == "https://x.test/file100.zip")
    }

    @Test func numbersWithoutZerosAreNotPadded() {
        #expect(Batch.expand("https://x.test/p[8-11].jpg").urls == ["https://x.test/p8.jpg", "https://x.test/p9.jpg", "https://x.test/p10.jpg", "https://x.test/p11.jpg"])
    }

    @Test func zerosOnTheEndValueAlsoPad() {
        #expect(Batch.expand("https://x.test/1/[1-002]").urls == ["https://x.test/1/001", "https://x.test/1/002"])
    }

    @Test func stepAndCountingDown() {
        #expect(Batch.expand("https://x.test/[0-10:5]").urls == ["https://x.test/0", "https://x.test/5", "https://x.test/10"])
        #expect(Batch.expand("https://x.test/[0-9:5]").urls == ["https://x.test/0", "https://x.test/5"])
        #expect(Batch.expand("https://x.test/[3-1]").urls == ["https://x.test/3", "https://x.test/2", "https://x.test/1"])
        #expect(Batch.expand("https://x.test/[10-01:3]").urls == ["https://x.test/10", "https://x.test/07", "https://x.test/04", "https://x.test/01"])
    }

    @Test func letters() {
        let r = Batch.expand("https://x.test/[a-e].png")
        #expect(r.urls.count == 5)
        #expect(r.urls.last == "https://x.test/e.png")
        #expect(Batch.expand("https://x.test/[Z-X:2]").urls == ["https://x.test/Z", "https://x.test/X"])
        #expect(Batch.expand("https://x.test/[a-Z]").error != nil)
    }

    @Test func severalRangesMakeEveryCombinationLeftmostSlowest() {
        let r = Batch.expand("https://x.test/s[1-2]/e[a-b].mp4")
        #expect(r.urls == ["https://x.test/s1/ea.mp4", "https://x.test/s1/eb.mp4", "https://x.test/s2/ea.mp4", "https://x.test/s2/eb.mp4"])
        #expect(r.total == 4)
    }

    @Test func choiceLists() {
        #expect(Batch.expand("https://x.test/a.{jpg,png}").urls == ["https://x.test/a.jpg", "https://x.test/a.png"])
        #expect(Batch.expand("https://x.test/{id}/x").error != nil)   // braces without a comma: no pattern at all
    }

    @Test func bracketsThatAreNotRangesStayAsTyped() {
        let r = Batch.expand("http://[::1]:8080/f[1-2].bin")
        #expect(r.ok, "\(r.error ?? "")")
        #expect(r.urls == ["http://[::1]:8080/f1.bin", "http://[::1]:8080/f2.bin"])
        #expect(Batch.expand("https://x.test/[]/[1-2]").urls.count == 2)
    }

    @Test func clearErrors() {
        #expect(Batch.expand("https://x.test/file.zip").error?.contains("no pattern") == true)
        #expect(Batch.expand("").error != nil)
        #expect(Batch.expand("https://x.test/[1-10:0]").error?.contains("step") == true)
        #expect(Batch.expand("https://x.test/[1-10:x]").error?.contains("step") == true)
        #expect(Batch.expand("mailto:x[1-3]@x.test").error?.contains("not a link Haul can download") == true)
        #expect(Batch.expand("ftp://x.test/[1-3]").urls[1] == "ftp://x.test/2")
        #expect(Batch.expand("file[1-3].zip").error?.contains("not a link Haul can download") == true)
        #expect(Batch.expand("https://x.test/[1-z]").error?.contains("not a range") == true)
    }

    @Test func tooManyIsCappedWithTheTotal() {
        let r = Batch.expand("https://x.test/[1-1000]/[1-1000]")
        #expect(r.tooMany)
        #expect(!r.ok)
        #expect(r.total == 1_000_000)
        #expect(r.urls.count == Batch.defaultLimit)
        let small = Batch.expand("https://x.test/[1-20]", limit: 5)
        #expect(small.tooMany)
        #expect(small.urls.count == 5)
        let count = Batch.count("https://x.test/[1-20]")
        #expect(count.total == 20 && count.error == nil)
        #expect(Batch.count("https://x.test/[1-999999999][1-999999999][1-999999999]").total == Int64.max)
    }

    @Test func hugeNumbersGiveAClearErrorNotACrash() {
        for p in ["https://x.test/[-9223372036854775808-0]", "https://x.test/[0-9223372036854775807]",
                  "https://x.test/[-999999999999999999999-1]", "https://x.test/[1-1234567890123456789]"] {
            let r = Batch.expand(p)
            #expect(r.error?.contains("too big") == true, "\(p)")
            #expect(r.urls.isEmpty)
        }
        #expect(Batch.expandWildcard("https://x.test/*", from: "-9223372036854775808", to: "0").error != nil)
        let big = Batch.expand("https://x.test/[-999999999999999999-999999999999999999]")
        #expect(big.error == nil)
        #expect(big.total == 1_999_999_999_999_999_999)
        #expect(big.tooMany)
        #expect(big.urls.first == "https://x.test/-999999999999999999")
        #expect(Batch.count("https://x.test/[1-999999999999999999][1-999999999999999999]").total == Int64.max)
    }

    @Test func wildcardFormLikeIdm() {
        #expect(Batch.expandWildcard("https://x.test/img*.jpg", from: "1", to: "3", zeroPad: 3).urls
                == ["https://x.test/img001.jpg", "https://x.test/img002.jpg", "https://x.test/img003.jpg"])
        #expect(Batch.expandWildcard("https://x.test/*/*.png", from: "b", to: "c").urls == ["https://x.test/b/b.png", "https://x.test/c/c.png"])
        #expect(Batch.expandWildcard("https://x.test/*", from: "0", to: "10", step: 10).urls == ["https://x.test/0", "https://x.test/10"])
        #expect(Batch.expandWildcard("https://x.test/x.jpg", from: "1", to: "2").error != nil)
        #expect(Batch.expandWildcard("https://x.test/*", from: "1", to: "b").error != nil)
        #expect(Batch.expandWildcard("https://x.test/*", from: "a", to: "B").error != nil)
        // A literal [ in the wildcard form is not a range (escaped as %5B on the Mac; .NET keeps it).
        let literal = Batch.expandWildcard("https://x.test/[1-2]/*", from: "1", to: "1").urls
        #expect(literal.count == 1 && literal[0].contains("1-2"))
        #expect(Batch.expandWildcard("https://x.test/*", from: "1", to: "20000").tooMany)
    }
}
