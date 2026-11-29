#include "jalium_platform.h"

#include <TargetConditionals.h>

#if TARGET_OS_OSX
#include <cerrno>
#include <fcntl.h>
#include <signal.h>
#include <sys/wait.h>
#include <unistd.h>
#include <util.h>

JALIUM_PLATFORM_API int32_t jalium_apple_pty_spawn(
    int32_t slave_fd, const char* working_directory, char* const* argv, char* const* envp)
{
    if (slave_fd < 0 || !argv || !argv[0] || !envp)
        return -1;

    int status_pipe[2];
    if (pipe(status_pipe) != 0)
        return -1;

    // Keep the status pipe and the tty source away from the descriptor numbers
    // replaced by login_tty. The writer closes automatically on successful exec.
    const int status_writer = fcntl(status_pipe[1], F_DUPFD_CLOEXEC, STDERR_FILENO + 1);
    close(status_pipe[1]);
    if (status_writer < 0 || fcntl(status_pipe[0], F_SETFD, FD_CLOEXEC) < 0)
    {
        close(status_pipe[0]);
        if (status_writer >= 0)
            close(status_writer);
        return -1;
    }

    const int terminal = fcntl(slave_fd, F_DUPFD_CLOEXEC, STDERR_FILENO + 1);
    if (terminal < 0)
    {
        close(status_pipe[0]);
        close(status_writer);
        return -1;
    }

    const pid_t child = fork();
    if (child == 0)
    {
        close(status_pipe[0]);
        // login_tty creates the child session and explicitly assigns its
        // controlling terminal. Keep the child on the native, fork-safe path
        // until execve transfers control to the shell.
        if (login_tty(terminal) == 0
            && (!working_directory || !*working_directory || chdir(working_directory) == 0))
            execve(argv[0], argv, envp);

        const int failed = errno;
        while (write(status_writer, &failed, sizeof(failed)) < 0 && errno == EINTR) {}
        _exit(127);
    }

    close(terminal);
    close(status_writer);
    if (child < 0)
    {
        close(status_pipe[0]);
        return -1;
    }

    int failed;
    ssize_t count;
    do
    {
        count = read(status_pipe[0], &failed, sizeof(failed));
    } while (count < 0 && errno == EINTR);
    const int failure = count < 0 ? errno : count == sizeof(failed) ? failed : EIO;
    close(status_pipe[0]);

    if (count == 0)
        return child;

    // Reap a failed launch here so the session never takes ownership of it.
    if (count < 0)
        kill(child, SIGKILL);
    while (waitpid(child, nullptr, 0) < 0 && errno == EINTR) {}
    errno = failure;
    return -1;
}

#else
JALIUM_PLATFORM_API int32_t jalium_apple_pty_spawn(int32_t, const char*, char* const*, char* const*)
{
    return -1;
}
#endif
