BEGIN {
    if (request !~ /^[a-zA-Z0-9._:-]+$/) exit 1
}
{
    if ($1 == "user" && $2 == "policy_probe") invalid = 1
    if ($1 == "user" && $2 == "ocr_worker") {
        workers++
        for (i = 3; i <= NF; i++) {
            if ($i ~ /^#[a-f0-9]+$/ && length($i) == 65) {
                hashes++
                hash = $i
            }
            if ($i == "(~" request) matched = 1
        }
    }
    print
}
END {
    if (invalid || workers != 1 || hashes != 1 || !matched) exit 1
    print "user policy_probe reset on " hash " resetchannels -@all (~" request " +exists +xlen +xinfo|groups)"
}
