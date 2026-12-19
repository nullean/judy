# TEMPLATE: build/bump-tap.sh fills in the __...__ placeholders from a published release's SHA256SUMS and writes the
# result to nullean/homebrew-tap as Formula/judy.rb.
class Judy < Formula
  desc "Measure, judge and improve your Elasticsearch search"
  homepage "https://github.com/nullean/judy"
  version "__VERSION__"
  license "MIT"

  on_macos do
    # Developer ID signed and notarized. There is no Intel build.
    depends_on arch: :arm64
    url "https://github.com/nullean/judy/releases/download/__VERSION__/judy-__VERSION__-osx-arm64.zip"
    sha256 "__SHA256_OSX_ARM64__"
  end

  on_linux do
    on_arm do
      url "https://github.com/nullean/judy/releases/download/__VERSION__/judy-__VERSION__-linux-arm64.tar.gz"
      sha256 "__SHA256_LINUX_ARM64__"
    end
    on_intel do
      url "https://github.com/nullean/judy/releases/download/__VERSION__/judy-__VERSION__-linux-x64.tar.gz"
      sha256 "__SHA256_LINUX_X64__"
    end
  end

  livecheck do
    url :stable
    strategy :github_latest
  end

  def install
    bin.install "judy"
  end

  test do
    system bin/"judy", "version"
  end
end
