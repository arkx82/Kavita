#! /bin/bash
# GDS: packages Kavita for one runtime as _output/kavita-<rid>.tar.gz (a Kavita/ folder), the layout
# arkx82/docker-kavita unpacks. Upstream dropped build.sh for its release tool in "New Build System (#4986)";
# this keeps the steps of release.yml (BuildFrontend, BuildServer) that the GDS assets need.
set -euo pipefail

RID="${1:-}"
if [[ -z "$RID" ]]; then
    echo "Usage: $0 <rid>   e.g. linux-x64, linux-arm64, linux-arm" >&2
    exit 1
fi

outputFolder="$PWD/_output"
packageFolder="$outputFolder/$RID/Kavita"

# Same kepubify v5.0.0 assets and hashes as release.yml. The server only runs a shipped
# kepubify whose hash it knows (KepubifyConverterService.DefaultShippedHashes)
KepubifyAsset()
{
    case "$1" in
        linux-x64)   echo "kepubify-linux-64bit cb77fe364f780feea8de4586600f7160c7516586c21d9a80b1504c6630389069" ;;
        linux-arm64) echo "kepubify-linux-arm64 6d6b44725f3161f3fa9f364c3c7cabd810a67e90420e18c84fe9f366c80d6782" ;;
        linux-arm)   echo "kepubify-linux-arm 57aa3e1a2d8e30af2ebce70e4c203889ee2b66d4b97c9d88a24b6f40b0de26a5" ;;
        *)           echo "" ;;
    esac
}

BuildUI()
{
    echo "== Building UI"
    rm -rf Kavita.Server/wwwroot/*
    (
        cd UI/Web
        npm ci --legacy-peer-deps
        npm run prod
    )
    mkdir -p Kavita.Server/wwwroot
    cp -R UI/Web/dist/browser/* Kavita.Server/wwwroot
}

PublishServer()
{
    echo "== Publishing server for $RID"
    rm -rf "$outputFolder"
    dotnet publish Kavita.Server/Kavita.Server.csproj -c Release --self-contained --runtime "$RID" -o "$packageFolder"

    # Publish can miss files the UI build just wrote
    cp -R Kavita.Server/wwwroot/* "$packageFolder/wwwroot"

    rm -rf "$packageFolder/BuildHost-net472" "$packageFolder/BuildHost-netcore" "$packageFolder/bin" "$packageFolder/config/cache-long"

    cp INSTALL.txt "$packageFolder/README.txt"
    cp LICENSE "$packageFolder/LICENSE.txt"
    mv "$packageFolder/Kavita.Server" "$packageFolder/Kavita"

    mkdir -p "$packageFolder/config"
    cp Kavita.Server/config/appsettings.json "$packageFolder/config/appsettings-init.json"
}

AddKepubify()
{
    local asset
    asset="$(KepubifyAsset "$RID")"
    if [[ -z "$asset" ]]; then
        echo "== No kepubify for $RID, Kobo kepub conversion stays off"
        return
    fi

    local name="${asset% *}" sha="${asset#* }"
    echo "== Adding $name"
    curl -fsSL "https://github.com/pgaskin/kepubify/releases/download/v5.0.0/$name" -o "$packageFolder/kepubify"
    echo "$sha  $packageFolder/kepubify" | sha256sum -c -
    chmod +x "$packageFolder/kepubify"
}

Package()
{
    echo "== Creating $outputFolder/kavita-$RID.tar.gz"
    tar -czf "$outputFolder/kavita-$RID.tar.gz" -C "$outputFolder/$RID" Kavita
}

BuildUI
PublishServer
AddKepubify
Package
