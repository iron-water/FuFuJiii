#define _GNU_SOURCE
#include <errno.h>
#include <fcntl.h>
#include <poll.h>
#include <signal.h>
#include <stdint.h>
#include <stdlib.h>
#include <sys/prctl.h>
#include <sys/types.h>
#include <sys/wait.h>
#include <time.h>
#include <unistd.h>

/* A host-owned supervisor. The guest never chooses the PID/group to signal.
 * A detached descendant may outlive its group: callers report cleanup unknown.
 */
static volatile sig_atomic_t stopping;
static void stop_signal(int sig) { (void)sig; stopping = 1; }
static int64_t now_ms(void) {
    struct timespec t;
    if (clock_gettime(CLOCK_MONOTONIC, &t) != 0) _exit(125);
    return (int64_t)t.tv_sec * 1000 + t.tv_nsec / 1000000;
}
static void stop_child(pid_t child, int grouped) {
    if (grouped) kill(-child, SIGKILL);
    kill(child, SIGKILL);
}
int main(int argc, char **argv) {
    if (argc < 3) return 125;
    char *end = NULL;
    long budget = strtol(argv[1], &end, 10);
    if (!end || *end || budget < 1000 || budget > 305000) return 125;
    signal(SIGTERM, stop_signal);
    signal(SIGINT, stop_signal);
    signal(SIGPIPE, SIG_IGN);
    prctl(PR_SET_CHILD_SUBREAPER, 1, 0, 0, 0);
    int ready[2];
    if (pipe(ready) != 0) return 125;
    pid_t owner = getpid();
    pid_t child = fork();
    if (child < 0) { close(ready[0]); close(ready[1]); return 125; }
    if (child == 0) {
        close(ready[0]);
        signal(SIGTERM, SIG_DFL);
        signal(SIGINT, SIG_DFL);
        signal(SIGPIPE, SIG_DFL);
        sigset_t empty;
        sigemptyset(&empty);
        sigprocmask(SIG_SETMASK, &empty, NULL);
        prctl(PR_SET_PDEATHSIG, SIGKILL, 0, 0, 0);
        if (getppid() != owner || setsid() < 0) _exit(125);
        if (write(ready[1], "R", 1) != 1) _exit(125);
        close(ready[1]);
        /* Commands have no interactive stdin. The supervisor owns cancellation. */
        int nullfd = open("/dev/null", O_RDONLY);
        if (nullfd < 0 || dup2(nullfd, STDIN_FILENO) < 0) _exit(125);
        if (nullfd != STDIN_FILENO) close(nullfd);
        execv(argv[2], argv + 2);
        _exit(125);
    }
    close(ready[1]);
    int grouped = 0, reason = 0, status = 0, reaped = 0;
    int64_t deadline = now_ms() + budget;
    for (;;) {
        /* Poll before waitpid so a successful child cannot leave its handshake
         * unread and prevent cleanup of background children in the group. */
        struct pollfd fds[2] = {{STDIN_FILENO, POLLIN | POLLHUP, 0},
                               {ready[0], POLLIN | POLLHUP, 0}};
        int polled = poll(fds, 2, 20);
        if (polled < 0 && errno != EINTR) { reason = 125; break; }
        if (!grouped && (fds[1].revents & POLLIN)) {
            char token;
            if (read(ready[0], &token, 1) == 1 && token == 'R') grouped = 1;
            close(ready[0]); ready[0] = -1;
        }
        pid_t done = waitpid(child, &status, WNOHANG);
        if (done == child) { reaped = 1; break; }
        if (done < 0 && errno != EINTR) { reason = 125; break; }
        if (stopping || fds[0].revents) { reason = 130; break; }
        if (now_ms() >= deadline) { reason = 124; break; }
    }
    close(ready[0]);
    stop_child(child, grouped);
    if (!reaped) {
        int64_t reap_deadline = now_ms() + 1000;
        while (now_ms() < reap_deadline) {
            pid_t done = waitpid(child, &status, WNOHANG);
            if (done == child) { reaped = 1; break; }
            if (done < 0 && errno != EINTR) break;
            struct timespec pause = {0, 10000000}; nanosleep(&pause, NULL);
        }
    }
    if (reason) return reason;
    if (!reaped) return 125;
    if (WIFEXITED(status)) return WEXITSTATUS(status);
    if (WIFSIGNALED(status)) return 128 + WTERMSIG(status);
    return 125;
}
