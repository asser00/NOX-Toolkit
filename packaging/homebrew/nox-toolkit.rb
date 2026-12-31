cask "nox-toolkit" do
  arch arm: "osx-arm64", intel: "osx-x64"

  version "4.4.0"
  sha256 arm:   "cff032497d0a7d9a44a086fa4ba46b37c27c93fa3cf79eec57ff5fd3e6c0f717",
         intel: "822c7085c96b19c5ededc0521358ab69df017b33e1509d1a34dd639f6f46d387"

  url "https://github.com/asser00/NOX-Toolkit/releases/download/v#{version}/NOXToolkit-#{arch}.dmg"
  name "NOX Toolkit"
  desc "Open-source performance monitor, network tracker, and modular PC toolbox"
  homepage "https://github.com/asser00/NOX-Toolkit"

  app "NOX Toolkit.app"
end
