cask "nox-toolkit" do
  arch arm: "osx-arm64", intel: "osx-x64"

  version "4.0.0"
  sha256 arm:   "REPLACE_WITH_ARM64_DMG_SHA256",
         intel: "REPLACE_WITH_X64_DMG_SHA256"

  url "https://github.com/asser00/NOX-Toolkit/releases/download/v#{version}/NOXToolkit-#{arch}.dmg"
  name "NOX Toolkit"
  desc "Open-source performance monitor, network tracker, and modular PC toolbox"
  homepage "https://github.com/asser00/NOX-Toolkit"

  app "NOX Toolkit.app"
end
