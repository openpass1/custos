namespace Custos.Helper;

internal static partial class SnapshotSqlite
{
    // Fixed code and numeric lengths only. No path, SQL, SQLite options or environment supplied
    // by the peer. Neither the live source nor the snapshot is visible inside the worker.
    private const string WorkerCode = """
        import ctypes as c, os, resource, sqlite3, struct, sys

        def require(condition):
            if not condition:
                raise ValueError()

        libc = c.CDLL(None)
        sec = c.CDLL('libseccomp.so.2')
        require(sqlite3.sqlite_version_info >= (3,31,0))
        if len(sys.argv) == 1:
            os._exit(0)

        size, wal, parent = map(int, sys.argv[1:])
        limit = size + wal
        os.umask(0o077)
        os.closerange(3, max(65536, os.sysconf('SC_OPEN_MAX')))
        for setting, n in [(resource.RLIMIT_CORE,0), (resource.RLIMIT_AS,256<<20),
                           (resource.RLIMIT_FSIZE,max(limit,1<<20)), (resource.RLIMIT_NOFILE,32)]:
            resource.setrlimit(setting,(n,n))
        os.chroot('work')
        os.chdir('/')
        os.setgroups([])
        os.setresgid(65534,65534,65534)
        os.setresuid(65534,65534,65534)
        # Do not rely on the launching service's securebits or inherited capabilities.
        require(libc.capset((c.c_uint32*2)(0x20080522,0),(c.c_uint32*6)()) == 0)
        resource.setrlimit(resource.RLIMIT_NPROC,(0,0))
        require(os.getresuid() == (65534,)*3 and os.getresgid() == (65534,)*3 and not os.getgroups())
        # No core, ptrace by another process of the same uid, privileges or orphan worker.
        for option, value in [(4,0), (38,1), (1,9)]:
            require(libc.prctl(option,value,0,0,0) == 0)
        require(os.getppid() == parent)

        # Only the standard streams and files in the empty jail remain. No exec, socket,
        # process creation, signals to other processes, mount, ptrace or namespace syscalls.
        sec.seccomp_init.restype = c.c_void_p
        sec.seccomp_rule_add.argtypes = [c.c_void_p, c.c_uint32, c.c_int, c.c_uint]
        sec.seccomp_load.argtypes = [c.c_void_p]
        rules = sec.seccomp_init(0x00050001) # EPERM by default
        require(rules)
        calls = ('read readv pread64 write writev pwrite64 lseek close open openat '
                 'stat lstat fstat newfstatat statx fstatfs statfs access faccessat faccessat2 '
                 'fcntl flock fdatasync fsync ftruncate unlink unlinkat fchmod getcwd '
                 'readlink readlinkat brk mmap munmap mprotect mremap madvise futex '
                 'clock_gettime clock_nanosleep nanosleep gettimeofday getrandom '
                 'getpid gettid getuid geteuid getgid getegid rt_sigreturn rt_sigaction '
                 'rt_sigprocmask exit exit_group')
        for name in calls.split():
            nr = sec.seccomp_syscall_resolve_name(name.encode('ascii'))
            if nr >= 0:
                require(sec.seccomp_rule_add(rules,0x7fff0000,nr,0) == 0)
        require(sec.seccomp_load(rules) == 0)

        def receive(name, count):
            with open(name,'xb') as f:
                while count:
                    chunk = sys.stdin.buffer.read(min(count,65536))
                    require(chunk)
                    require(f.write(chunk) == len(chunk))
                    count -= len(chunk)

        receive('main',size)
        if wal:
            receive('main-wal',wal)
        require(not sys.stdin.buffer.read(1))

        with open('main','rb') as f:
            header = f.read(100)
        require(header[:16] == b'SQLite format 3\0')
        ps = int.from_bytes(header[16:18],'big')
        ps = 65536 if ps == 1 else ps
        require(512 <= ps <= 65536 and not ps & (ps - 1) and not size % ps)

        def validate_wal(f):
            # SQLite normally ignores an invalid tail. A backup must not silently report
            # success for stale main pages when a damaged or incomplete WAL was captured.
            raw = f.read(32)
            magic, version, page, sequence, s1, s2, a, b = struct.unpack('>8I',raw)
            require(magic in (0x377f0682,0x377f0683) and version == 3007000 and page == ps)
            pair = '<II' if magic == 0x377f0682 else '>II'
            def checksum(data, x, y):
                for i,j in struct.iter_unpack(pair,data):
                    x = (x+i+y) & 0xffffffff
                    y = (y+j+x) & 0xffffffff
                return x,y
            require(checksum(raw[:24],0,0) == (a,b))
            frames, extra = divmod(wal-32,ps+24)
            require(frames >= 0 and not extra)
            committed, prior = None, None
            for i in range(frames):
                raw = f.read(24)
                number, pages, salt1, salt2, x, y = struct.unpack('>6I',raw)
                data = f.read(ps)
                require(len(data) == ps and 0 < number*ps <= limit and pages*ps <= limit)
                salts = (salt1,salt2)
                if prior is None and salts != (s1,s2):
                    # RESTART may overwrite only a prefix of a checkpointed WAL. Accept
                    # one older generation only, after a verified current commit. Its
                    # first remaining frame has lost the preceding checksum. Require an
                    # exact checkpointed page and at least one successor to check its seed.
                    require(sequence and committed and i+1 < frames and pages == 0)
                    require(salt1 == ((s1-1) & 0xffffffff) and salt2 != s2)
                    with open('main','rb') as previous:
                        previous.seek((number-1)*ps)
                        require(previous.read(ps) == data)
                    prior, a, b = salts, x, y
                    continue
                require(salts == (prior or (s1,s2)))
                a,b = checksum(data,*checksum(raw[:8],a,b))
                require((a,b) == (x,y))
                # A transaction may spill dirty pages before it commits. SQLite replays
                # only through the last commit. Still validate every trailing frame.
                if pages and prior is None:
                    committed = pages
            if prior is not None:
                require(pages*ps == size)
            return committed

        committed = None
        if wal:
            require(header[18:20] == b'\x02\x02')
            with open('main-wal','rb') as f:
                committed = validate_wal(f)

        def connect(name):
            db = sqlite3.connect(name, uri=True, timeout=0)
            if hasattr(db,'enable_load_extension'):
                db.enable_load_extension(False)
            db.execute('PRAGMA trusted_schema=OFF')
            require(db.execute('PRAGMA trusted_schema').fetchone() == (0,))
            db.execute('PRAGMA temp_store=MEMORY')
            db.execute('PRAGMA mmap_size=0')
            db.execute('PRAGMA cache_size=-4096')
            return db

        src = connect('file:/main?mode=ro')
        src.execute('PRAGMA query_only=ON')
        pages = src.execute('PRAGMA page_count').fetchone()[0]
        require(0 < pages*ps <= limit and (committed is None or committed == pages))
        dst = connect('file:/copy?mode=rwc')
        def progress(status, left, total):
            require(status in (0,101) and total == pages)
        src.backup(dst,pages=256,progress=progress,sleep=0)
        src.close()
        require(dst.execute('PRAGMA journal_mode=DELETE').fetchone() == ('delete',))
        require(dst.execute('PRAGMA quick_check(1)').fetchall() == [('ok',)])
        dst.close()
        with open('copy','rb') as f:
            os.unlink('copy')
            header = f.read(100)
            require(header[18:20] == b'\x01\x01' and int.from_bytes(header[28:32],'big') == pages)
            require(header[24:28] == header[92:96] and header[21:24] == bytes((64,32,32)))
            require(os.fstat(f.fileno()).st_size == pages*ps)
            f.seek(0)
            while True:
                block = f.read(65536)
                if not block:
                    break
                require(sys.stdout.buffer.write(block) == len(block))
        sys.stdout.buffer.flush()
        os._exit(0)
        """;
}
