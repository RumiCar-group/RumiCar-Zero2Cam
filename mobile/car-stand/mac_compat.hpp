// The Linux calls that rumicar-core's network and process code uses, for the
// car stand on a Mac (force-included; the car itself never sees this file).
#pragma once

#include <fcntl.h>
#include <netinet/tcp.h>
#include <poll.h>
#include <sys/socket.h>
#include <unistd.h>

#ifndef SOCK_CLOEXEC
#define SOCK_CLOEXEC 0
#endif
#ifndef MSG_NOSIGNAL
#define MSG_NOSIGNAL 0   // SIGPIPE is ignored by main()
#endif
#ifndef TCP_USER_TIMEOUT
#define TCP_USER_TIMEOUT TCP_NODELAY   // no such timeout: the client's silence still ends its connection
#endif
#ifndef POLLRDHUP
#define POLLRDHUP POLLHUP
#endif
#if !defined(__linux__)
inline int accept4(int fd, sockaddr* addr, socklen_t* len, int) { return ::accept(fd, addr, len); }
inline int pipe2(int fds[2], int) { return ::pipe(fds); }
#endif
