cask "nox-toolkit" do
  arch arm: "osx-arm64", intel: "osx-x64"

  version "4.3.0"
  sha256 arm:   "d04f83b069ad8a263ae10800f19ffa77a149cbb099b275bfba46c6e0b8be35fd",
         intel: "2696395687d80dca832de9fbdc4b73211ba0c59990d357e5bab22e26852e3582"

  url "https://github.com/asser00/NOX-Toolkit/releases/download/v#{version}/NOXToolkit-#{arch}.dmg"
  name "NOX Toolkit"
  desc "Open-source performance monitor, network tracker, and modular PC toolbox"
  homepage "https://github.com/asser00/NOX-Toolkit"

  app "NOX Toolkit.app"
end
