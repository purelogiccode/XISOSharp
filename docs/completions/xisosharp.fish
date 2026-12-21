# fish completion for the XISOSharp CLI.
#
# Install:
#   cp xisosharp.fish ~/.config/fish/completions/XISOSharp.fish
# or source it from config.fish.

function __xisosharp_complete
    set -l verbs validate rebuild build-image image-spec compress cso cci \
        decompress uncso decso uncci checksum split join joinsplit convert \
        hash verify-hashes verify-hash verify-dat verify-dats title-info title stfs-info god-info xrd xbe-image xex-image \
        disc-info iso9660-info apply-skeleton file-hashes

    set -l short_flags -h -v -c -x -l -t -i -V -r -q -Q -s -D -m -y -n \
        -d -o -O -X -f

    set -l long_flags \
        --help --version --unpack --pack --ls --xex-info --xbe-info \
        --xbe-image --md5 --sha256 --validate --validate-strict \
        --validate-checksums --validate-report --validate-attrs --validate-deterministic-attrs \
        --validate-layout --validate-timestamp --repair --salvage \
        --repair-out --salvage-manifest --manifest --dry-run --dryrun --copy-out --copy-in --no-backup --allow-grow --grow \
        --yes --no --quiet --skip-sectors --offset --prepend-sectors --preserve-attrs \
        --charset --name-charset --base-sector --iso9660-info \
        --file-time --filetime --get-filetime --set-filetime --layout \
        --sector-layout --ranges --is-optimized --checksum --silent --json \
        --progress-json --report-json \
        --batch --batch-recursive --skip-existing --continue-on-error \
        --name-policy --delete-source --jobs --policy --all --best \
        --compress --zar --video --random --seed --wipe --trim --petrify \
        --update --security-sectors --sectors --ciso-level --ciso-version \
        --ciso-split --cci-level --cci-split --level --split --format \
        --output-name --output --map --file --type --size --ignore-extra \
        --verify-hashes --xex-image --disc-info --apply-skeleton --file-hashes \
        --zar-level --deterministic --strict-names --symlink-mode --algorithm --algo --hash --hashes \
        --dmi-info --ss-info --clean-ss --repair-ss --rebuild-ss --dmi --ss --ssv2 --fix --recursive \
        --allow-missing-filler --allow-missing-security-sectors --allow-missing-video --rebuild-mode --playable --sectors-out --export-sectors --export-ss --export-dmi --remove-update \
        --deep --verify-data --petrify-hash --petrify-algorithm --stfs-info --god-info \
        --remove --move --rename --mkdir --set-attrs --xrd

    for cmd in XISOSharp xisosharp
        # Verbs.
        for verb in $verbs
            complete -c $cmd -n "not __fish_seen_subcommand_from $verbs" \
                -a $verb -d $verb
        end

        # Short and long flags.
        for flag in $short_flags
            complete -c $cmd -s (string sub -s 2 -- $flag)
        end
        for flag in $long_flags
            complete -c $cmd -l (string sub -s 3 -- $flag)
        end

        # Documented value sets.
        complete -c $cmd -l format -x -a "cso cci iso zar"
        complete -c $cmd -l ciso-version -x -a "1 2 auto"
        complete -c $cmd -l ciso-level -x -a "0 1 2 3 4 5 6 7 8 9"
        complete -c $cmd -l cci-level -x -a "0 1 2 3 4 5 6 7 8 9 10 11 12"
        complete -c $cmd -l level -x -a "0 1 2 3 4 5 6 7 8 9"
        complete -c $cmd -l name-policy -x -a "reject sanitize skip auto-rename warn"
        complete -c $cmd -l charset -x -a "latin1 cp1252"
        complete -c $cmd -l name-charset -x -a "latin1 cp1252"
        complete -c $cmd -l symlink-mode -x -a "follow skip reject"
        complete -c $cmd -l policy -x -a "skip overwrite auto-rename"
        complete -c $cmd -l type -x -a "logo title save"
        complete -c $cmd -l size -x -a "half halves"
        complete -c $cmd -l jobs -x -a "1 2 4 8 16 32 64"
        complete -c $cmd -l algorithm -x -a "sha1 sha256 md5"
        complete -c $cmd -l algo -x -a "sha1 sha256 md5"
        complete -c $cmd -l zar-level -x -a "1 6 9 12 16 19 22"

        # File name completion after the first positional argument.
        complete -c $cmd -f -n "__fish_seen_subcommand_from $verbs" \
            -a "(__fish_complete_path)"
    end
end

__xisosharp_complete
