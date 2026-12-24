/* Drives a dwnx connection, the QMux library of ngtcp2's authors, on the caller's clock and over the caller's bytes. */
#include <stdlib.h>
#include <string.h>

#include <dwnx/dwnx.h>

#define RECORD 16384

typedef struct qmux {
  dwnx_conn *conn;
  int (*received)(void *user, uint64_t offset, const uint8_t *data, size_t len);
  void *user;
  const uint8_t *stream;
  uint64_t available;
  uint64_t taken;
  int is_open;
} qmux;

static void fill_random(uint8_t *dest, size_t len) { memset(dest, 0x5a, len); }

static int received(dwnx_conn *conn, uint32_t flags, int64_t stream_id, uint64_t offset, const uint8_t *data,
                    size_t len, void *user, void *stream_user) {
  qmux *q = user;
  (void)flags;
  (void)stream_user;
  if (q->received(q->user, offset, data, len))
    return DWNX_ERR_CALLBACK_FAILURE;
  dwnx_conn_extend_max_offset(conn, len);
  return dwnx_conn_extend_max_stream_offset(conn, stream_id, len);
}

/* The one stream exists from the start, so a client opens it as soon as it may. */
static int may_open(dwnx_conn *conn, uint64_t max_streams, void *user) {
  qmux *q = user;
  int64_t stream_id;
  (void)max_streams;
  if (q->is_open)
    return 0;
  q->is_open = 1;
  return dwnx_conn_open_bidi_stream(conn, &stream_id, NULL);
}

static int opened(dwnx_conn *conn, int64_t stream_id, void *user) {
  qmux *q = user;
  (void)conn;
  if (stream_id == 0)
    q->is_open = 1;
  return 0;
}

void qmux_free(qmux *q) {
  if (!q)
    return;
  dwnx_conn_del(q->conn);
  free(q);
}

qmux *qmux_new(int server, uint64_t window,
               int (*on_received)(void *user, uint64_t offset, const uint8_t *data, size_t len), void *user) {
  qmux *q = calloc(1, sizeof(*q));
  dwnx_settings settings;
  dwnx_transport_params params;
  dwnx_callbacks callbacks = {
      .rand = fill_random,
      .recv_stream_data = received,
      .stream_open = opened,
      .extend_max_local_streams_bidi = server ? NULL : may_open,
  };

  if (!q)
    return NULL;
  q->received = on_received;
  q->user = user;
  dwnx_settings_default(&settings);
  dwnx_transport_params_default(&params);
  params.initial_max_stream_data_bidi_local = window;
  params.initial_max_stream_data_bidi_remote = window;
  params.initial_max_data = (1ULL << 62) - 1;
  params.initial_max_streams_bidi = server ? 1 : 0;
  if ((server ? dwnx_conn_server_new : dwnx_conn_client_new)(&q->conn, &callbacks, &settings, &params, NULL, q)) {
    free(q);
    return NULL;
  }
  return q;
}

/* The stream's bytes stay the caller's and must not move while the connection lives. */
void qmux_offer(qmux *q, const uint8_t *stream, uint64_t available) {
  q->stream = stream;
  q->available = available;
}

int64_t qmux_write(qmux *q, uint8_t *dest, uint64_t now) {
  dwnx_ssize taken = -1, written = DWNX_ERR_WRITE_MORE;
  size_t left = (size_t)(q->available - q->taken);

  if (left && q->is_open)
    written = dwnx_conn_write_stream(q->conn, dest, RECORD, &taken, DWNX_WRITE_STREAM_FLAG_NONE, 0,
                                     q->stream + q->taken, left, now);
  if (taken > 0)
    q->taken += (uint64_t)taken;
  if (written == DWNX_ERR_WRITE_MORE || written == DWNX_ERR_STREAM_DATA_BLOCKED)
    written = dwnx_conn_write_record(q->conn, dest, RECORD, now);
  return written;
}

/* Nothing until everything offered is out. */
int64_t qmux_close(qmux *q, uint8_t *dest, uint64_t code, uint64_t now) {
  dwnx_ccerr reason;
  if (q->taken < q->available)
    return 0;
  dwnx_ccerr_set_application_error(&reason, code, NULL, 0);
  return dwnx_conn_write_connection_close(q->conn, dest, RECORD, &reason, now);
}

int qmux_read(qmux *q, const uint8_t *data, uint64_t len, uint64_t now) {
  return dwnx_conn_read(q->conn, data, (size_t)len, now);
}

int qmux_is_draining(int error) { return error == DWNX_ERR_DRAINING; }

uint64_t qmux_close_code(int error) { return dwnx_err_infer_quic_transport_error_code(error); }

const char *qmux_error(int code) { return dwnx_strerror(code); }
