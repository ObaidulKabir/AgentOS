namespace AgentOS.Agent.Sandbox;

/// <summary>
/// The scripts that give a workspace a disk of fixed size (ADR-0058, decision 16). A container tool's own size option for a volume is
/// ignored or refused on most disks, so the workspace is a file system in a file of exactly its limit, and the kernel enforces it.
/// These run in the runtime's own helper container, never in a command's. Their arguments are names and numbers the runtime made.
/// </summary>
internal static class WorkspaceDisk
{
    /// <summary>The runtime's helper: Ubuntu 24.04, for its <c>mkfs.ext4</c>, <c>losetup</c> and <c>tar</c>.</summary>
    public const string HelperImage = "ubuntu@sha256:541f4bc68ba6724c7bbf055e3f8e9fd1be134f690a5521a22e7904249ed82f09";

    /// <summary>The user commands run as: not root, and no user of the host.</summary>
    public const string User = "10001:10001";

    /// <summary>Arguments: image file, bytes, files. The journal is off: a copy that a power cut damages is made again.</summary>
    public const string Create = """
        set -eu
        truncate -s "$2" "/disk/$1"
        mkfs.ext4 -q -F -m 0 -N "$3" -O ^has_journal -E root_owner=10001:10001,nodiscard "/disk/$1"
        """;

    /// <summary>
    /// Sets <c>dev</c> to the loop device that holds the file, or to nothing. The file's name is unique, so it is looked up by name: a second
    /// device on one file would let two mounts write over each other. A file that was deleted no longer matches.
    /// </summary>
    private const string Find = """
        set -eu
        dev=""
        for backing in /sys/block/loop*/loop/backing_file; do
          [ -r "$backing" ] || continue
          case "$(cat "$backing" 2>/dev/null || true)" in
            */"$1") dev="/dev/$(echo "$backing" | cut -d/ -f4)" ;;
          esac
        done
        node() { [ -b "$1" ] || mknod "$1" b 7 "${1#/dev/loop}"; }

        """;

    /// <summary>Argument: image file. Prints <c>missing</c>, or <c>ready</c> or <c>empty</c> and the device. A lock keeps two hosts from attaching it twice.</summary>
    public const string Attach = """
        [ -f "/disk/$1" ] || { echo missing; exit 0; }
        exec 9>/disk/lock
        flock 9

        """ + Find + """
        tries=0
        while [ -z "$dev" ]; do
          tries=$((tries + 1))
          [ "$tries" -le 20 ] || { echo "no free loop device" >&2; exit 1; }
          free="$(losetup -f | cut -d" " -f1)"
          node "$free"
          if losetup "$free" "/disk/$1"; then dev="$free"; else sleep 0.2; fi
        done
        if [ -f /disk/ready ]; then echo "ready $dev"; else echo "empty $dev"; fi
        """;

    public const string Detach = Find + """
        if [ -n "$dev" ]; then node "$dev"; losetup -d "$dev"; fi
        """;

    /// <summary>Takes the first content from standard input, as the workspace's own user.</summary>
    public const string Fill = """
        set -eu
        rmdir /workspace/lost+found 2>/dev/null || true
        tar -xf - -C /workspace --no-same-owner
        """;

    /// <summary>Tries to write twice the disk's size, then tells how much fitted. Used once at start, on a small disk.</summary>
    public const string Probe = """
        dd if=/dev/zero of=/workspace/fill bs=1M count="$1" 2>/dev/null && echo "not enforced" && exit 0
        [ -s /workspace/fill ] || { echo "not writable"; exit 0; }
        echo enforced
        """;
}
