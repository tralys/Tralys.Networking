/*
 * Starts an ngtcp2 connection with keys from outside and no handshake, and drives it on the caller's clock.
 *
 * judge_new follows setup_default_server_with_options and setup_default_client_with_options in ngtcp2's
 * tests/ngtcp2_conn_test.c, which is under this licence:
 *
 * The MIT License
 *
 * Copyright (c) 2017 ngtcp2 contributors
 *
 * Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
 * documentation files (the "Software"), to deal in the Software without restriction, including without limitation
 * the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and
 * to permit persons to whom the Software is furnished to do so, subject to the following conditions:
 *
 * The above copyright notice and this permission notice shall be included in all copies or substantial portions of
 * the Software.
 *
 * THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO
 * THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
 * AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF
 * CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS
 * IN THE SOFTWARE.
 */
#include <stdlib.h>
#include <string.h>

#include "ngtcp2_conn.h"

#define TAG 16
#define DATAGRAM 1200

typedef struct judge_calls {
  int (*seal)(void *user, uint8_t *dest, const uint8_t *plain, size_t plainlen, const uint8_t *nonce,
              const uint8_t *aad, size_t aadlen);
  int (*open)(void *user, uint8_t *dest, const uint8_t *sealed, size_t sealedlen, const uint8_t *nonce,
              const uint8_t *aad, size_t aadlen);
  int (*mask)(void *user, int sending, uint8_t *dest, const uint8_t *sample);
  void (*random)(void *user, uint8_t *dest, size_t len);
  int (*received)(void *user, uint64_t offset, const uint8_t *data, size_t len);
} judge_calls;

typedef struct judge_setup {
  int server;
  uint8_t server_id[8];
  uint8_t send_iv[12];
  uint8_t receive_iv[12];
  uint8_t server_token[16];
  uint64_t window;
  uint64_t peer_window;
  uint64_t now;
  uint64_t peer_ids;
} judge_setup;

typedef struct judge {
  ngtcp2_conn *conn;
  judge_calls calls;
  void *user;
  int server;
  const uint8_t *stream;
  uint64_t available;
  uint64_t taken;
  uint8_t sending;
  uint8_t receiving;
} judge;

static int seal(uint8_t *dest, const ngtcp2_crypto_aead *aead, const ngtcp2_crypto_aead_ctx *ctx,
                const uint8_t *plain, size_t plainlen, const uint8_t *nonce, size_t noncelen, const uint8_t *aad,
                size_t aadlen) {
  judge *j = ctx->native_handle;
  (void)aead;
  (void)noncelen;
  return j->calls.seal(j->user, dest, plain, plainlen, nonce, aad, aadlen) ? NGTCP2_ERR_CALLBACK_FAILURE : 0;
}

static int open_sealed(uint8_t *dest, const ngtcp2_crypto_aead *aead, const ngtcp2_crypto_aead_ctx *ctx,
                       const uint8_t *sealed, size_t sealedlen, const uint8_t *nonce, size_t noncelen,
                       const uint8_t *aad, size_t aadlen) {
  judge *j = ctx->native_handle;
  (void)aead;
  (void)noncelen;
  return j->calls.open(j->user, dest, sealed, sealedlen, nonce, aad, aadlen) ? NGTCP2_ERR_DECRYPT : 0;
}

static int mask(uint8_t *dest, const ngtcp2_crypto_cipher *hp, const ngtcp2_crypto_cipher_ctx *ctx,
                const uint8_t *sample) {
  uint8_t *side = ctx->native_handle;
  judge *j = *side ? (judge *)(void *)(side - offsetof(judge, sending))
                   : (judge *)(void *)(side - offsetof(judge, receiving));
  (void)hp;
  return j->calls.mask(j->user, *side, dest, sample) ? NGTCP2_ERR_CALLBACK_FAILURE : 0;
}

static void fill_random(uint8_t *dest, size_t len, const ngtcp2_rand_ctx *ctx) {
  judge *j = ctx->native_handle;
  j->calls.random(j->user, dest, len);
}

static int received(ngtcp2_conn *conn, uint32_t flags, int64_t stream_id, uint64_t offset, const uint8_t *data,
                    size_t len, void *user, void *stream_user) {
  judge *j = user;
  (void)flags;
  (void)stream_user;
  if (j->calls.received(j->user, offset, data, len))
    return NGTCP2_ERR_CALLBACK_FAILURE;
  ngtcp2_conn_extend_max_offset(conn, len);
  return ngtcp2_conn_extend_max_stream_offset(conn, stream_id, len);
}

static int new_id(ngtcp2_conn *conn, ngtcp2_cid *cid, ngtcp2_stateless_reset_token *token, size_t len, void *user) {
  judge *j = user;
  (void)conn;
  cid->datalen = len;
  j->calls.random(j->user, cid->data, len);
  j->calls.random(j->user, token->data, sizeof(token->data));
  return 0;
}

static int challenge(ngtcp2_conn *conn, ngtcp2_path_challenge_data *data, void *user) {
  judge *j = user;
  (void)conn;
  j->calls.random(j->user, data->data, sizeof(data->data));
  return 0;
}

static void delete_aead(ngtcp2_conn *conn, ngtcp2_crypto_aead_ctx *ctx, void *user) {
  (void)conn;
  (void)ctx;
  (void)user;
}

static void delete_cipher(ngtcp2_conn *conn, ngtcp2_crypto_cipher_ctx *ctx, void *user) {
  (void)conn;
  (void)ctx;
  (void)user;
}

static int unused_client_initial(ngtcp2_conn *conn, void *user) {
  (void)conn;
  (void)user;
  return NGTCP2_ERR_CALLBACK_FAILURE;
}

static int unused_server_initial(ngtcp2_conn *conn, const ngtcp2_cid *dcid, void *user) {
  (void)dcid;
  return unused_client_initial(conn, user);
}

static int unused_crypto(ngtcp2_conn *conn, ngtcp2_encryption_level level, uint64_t offset, const uint8_t *data,
                         size_t len, void *user) {
  (void)level;
  (void)offset;
  (void)data;
  (void)len;
  return unused_client_initial(conn, user);
}

static int unused_retry(ngtcp2_conn *conn, const ngtcp2_pkt_hd *hd, void *user) {
  (void)hd;
  return unused_client_initial(conn, user);
}

/* ngtcp2 prepares the next keys ahead of any update. Neither end ever starts one, so these open nothing real. */
static int next_keys(ngtcp2_conn *conn, uint8_t *rx_secret, uint8_t *tx_secret, ngtcp2_crypto_aead_ctx *rx_ctx,
                     uint8_t *rx_iv, ngtcp2_crypto_aead_ctx *tx_ctx, uint8_t *tx_iv, const uint8_t *current_rx,
                     const uint8_t *current_tx, size_t len, void *user) {
  (void)conn, (void)current_rx, (void)current_tx;
  memset(rx_secret, 0xff, len);
  memset(tx_secret, 0xff, len);
  memset(rx_iv, 0xff, 12);
  memset(tx_iv, 0xff, 12);
  rx_ctx->native_handle = tx_ctx->native_handle = user;
  return 0;
}

static int unused_version(ngtcp2_conn *conn, uint32_t version, const ngtcp2_cid *dcid, void *user) {
  (void)version;
  (void)dcid;
  return unused_client_initial(conn, user);
}

/* The client's address changes from path to path, the server's never does. */
static void path_of(const judge *j, ngtcp2_path_storage *path, int number) {
  ngtcp2_sockaddr_in client = {0}, server = {0};
  client.sin_family = server.sin_family = NGTCP2_AF_INET;
  client.sin_port = (uint16_t)(2 + number);
  client.sin_addr.s_addr = (uint32_t)(2 + number);
  server.sin_port = 1;
  server.sin_addr.s_addr = 1;
  ngtcp2_sockaddr *local = (ngtcp2_sockaddr *)(j->server ? &server : &client);
  ngtcp2_sockaddr *remote = (ngtcp2_sockaddr *)(j->server ? &client : &server);
  ngtcp2_path_storage_init(path, local, sizeof(client), remote, sizeof(client), NULL);
}

static int number_of(const judge *j, const ngtcp2_path *path) {
  const ngtcp2_addr *client = j->server ? &path->remote : &path->local;
  return (int)((const ngtcp2_sockaddr_in *)(const void *)client->addr)->sin_port - 2;
}

void judge_free(judge *j) {
  if (!j)
    return;
  ngtcp2_conn_del(j->conn);
  free(j);
}

judge *judge_new(const judge_setup *setup, const judge_calls *calls, void *user) {
  static const uint8_t no_secret[32];
  ngtcp2_path_storage first;
  judge *j = calloc(1, sizeof(*j));
  ngtcp2_settings settings;
  ngtcp2_transport_params params, remote;
  ngtcp2_cid server_id, client_id = {0};
  ngtcp2_stateless_reset_token server_token;
  ngtcp2_crypto_ctx crypto = {0};
  ngtcp2_crypto_aead_ctx aead = {0};
  ngtcp2_crypto_cipher_ctx sending = {0}, receiving = {0};
  ngtcp2_ksl_it it;
  ngtcp2_scid *scid;
  int64_t stream_id;
  int rv;
  ngtcp2_callbacks callbacks = {
      .client_initial = unused_client_initial,
      .recv_client_initial = unused_server_initial,
      .recv_crypto_data = unused_crypto,
      .recv_retry = unused_retry,
      .update_key = next_keys,
      .version_negotiation = unused_version,
      .encrypt = seal,
      .decrypt = open_sealed,
      .hp_mask = mask,
      .rand = fill_random,
      .recv_stream_data = received,
      .delete_crypto_aead_ctx = delete_aead,
      .delete_crypto_cipher_ctx = delete_cipher,
      .get_new_connection_id2 = new_id,
      .get_path_challenge_data2 = challenge,
  };

  if (!j)
    return NULL;
  j->calls = *calls;
  j->user = user;
  j->server = setup->server;
  j->sending = 1;
  path_of(j, &first, 0);

  ngtcp2_cid_init(&server_id, setup->server_id, sizeof(setup->server_id));

  ngtcp2_settings_default(&settings);
  settings.initial_ts = setup->now;
  settings.max_tx_udp_payload_size = DATAGRAM;
  settings.no_pmtud = 1;
  settings.rand_ctx.native_handle = j;

  ngtcp2_transport_params_default(&params);
  params.initial_max_stream_data_bidi_local = setup->window;
  params.initial_max_stream_data_bidi_remote = setup->window;
  params.initial_max_data = NGTCP2_MAX_VARINT;
  params.initial_max_streams_bidi = setup->server ? 1 : 0;
  params.active_connection_id_limit = 8;

  if (setup->server) {
    params.original_dcid = server_id;
    params.original_dcid_present = 1;
    rv = ngtcp2_conn_server_new(&j->conn, &client_id, &server_id, &first.path, NGTCP2_PROTO_VER_V1,
                                &callbacks, &settings, &params, NULL, j);
  } else {
    rv = ngtcp2_conn_client_new(&j->conn, &server_id, &client_id, &first.path, NGTCP2_PROTO_VER_V1,
                                &callbacks, &settings, &params, NULL, j);
  }
  if (rv)
    goto fail;

  aead.native_handle = j;
  sending.native_handle = &j->sending;
  receiving.native_handle = &j->receiving;
  crypto.aead.max_overhead = TAG;
  crypto.max_encryption = 1ULL << 28;
  crypto.max_decryption_failure = 1ULL << 52;
  ngtcp2_conn_set_initial_crypto_ctx(j->conn, &crypto);
  ngtcp2_conn_set_crypto_ctx(j->conn, &crypto);
  /* ngtcp2 can only discard handshake keys it was given. These never touch a packet. */
  if (ngtcp2_conn_install_initial_key(j->conn, &aead, no_secret, &receiving, &aead, no_secret, &sending, 12) ||
      ngtcp2_conn_install_rx_handshake_key(j->conn, &aead, no_secret, 12, &receiving) ||
      ngtcp2_conn_install_tx_handshake_key(j->conn, &aead, no_secret, 12, &sending) ||
      ngtcp2_conn_install_rx_key(j->conn, no_secret, sizeof(no_secret), &aead, setup->receive_iv, 12, &receiving) ||
      ngtcp2_conn_install_tx_key(j->conn, no_secret, sizeof(no_secret), &aead, setup->send_iv, 12, &sending))
    goto fail;

  ngtcp2_conn_discard_initial_state(j->conn, setup->now);
  ngtcp2_conn_discard_handshake_state(j->conn, setup->now);
  j->conn->state = NGTCP2_CS_POST_HANDSHAKE;
  j->conn->flags &= ~NGTCP2_CONN_FLAG_CRUMBLE_INITIAL_CRYPTO;
  j->conn->flags |= NGTCP2_CONN_FLAG_INITIAL_PKT_PROCESSED | NGTCP2_CONN_FLAG_TLS_HANDSHAKE_COMPLETED |
                    NGTCP2_CONN_FLAG_HANDSHAKE_COMPLETED | NGTCP2_CONN_FLAG_HANDSHAKE_CONFIRMED |
                    NGTCP2_CONN_FLAG_DCID_STATUS_STARTED;
  j->conn->dcid.current.flags |= NGTCP2_DCID_FLAG_PATH_VALIDATED;
  if (!setup->server) {
    memcpy(server_token.data, setup->server_token, sizeof(server_token.data));
    ngtcp2_dcid_set_token(&j->conn->dcid.current, &server_token);
  }
  j->conn->negotiated_version = NGTCP2_PROTO_VER_V1;
  j->conn->handshake_confirmed_ts = setup->now;

  it = ngtcp2_ksl_begin(&j->conn->scid.set);
  scid = ngtcp2_ksl_it_get(&it);
  scid->flags |= NGTCP2_SCID_FLAG_USED;
  if (ngtcp2_pq_push(&j->conn->scid.used, &scid->pe))
    goto fail;

  ngtcp2_transport_params_default(&remote);
  remote.initial_max_stream_data_bidi_local = setup->peer_window;
  remote.initial_max_stream_data_bidi_remote = setup->peer_window;
  remote.initial_max_data = NGTCP2_MAX_VARINT;
  remote.initial_max_streams_bidi = setup->server ? 0 : 1;
  remote.active_connection_id_limit = setup->peer_ids;
  remote.initial_scid = setup->server ? client_id : server_id;
  remote.initial_scid_present = 1;
  if (!setup->server) {
    remote.original_dcid = server_id;
    remote.original_dcid_present = 1;
  }
  if (ngtcp2_conn_set_remote_transport_params(j->conn, &remote) || ngtcp2_conn_start_dcid_status(j->conn))
    goto fail;
  if (!setup->server && ngtcp2_conn_open_bidi_stream(j->conn, &stream_id, NULL))
    goto fail;
  return j;

fail:
  judge_free(j);
  return NULL;
}

/* The stream's bytes stay the caller's and must not move while the connection lives. */
void judge_offer(judge *j, const uint8_t *stream, uint64_t available) {
  j->stream = stream;
  j->available = available;
}

int64_t judge_write(judge *j, uint8_t *dest, int32_t *number, uint64_t now) {
  ngtcp2_path_storage path;
  ngtcp2_ssize taken = -1, written;
  ngtcp2_vec data = {(uint8_t *)j->stream + j->taken, (size_t)(j->available - j->taken)};

  ngtcp2_path_storage_zero(&path);
  int offering = data.len && ngtcp2_conn_find_stream(j->conn, 0) != NULL;
  written = ngtcp2_conn_writev_stream(j->conn, &path.path, NULL, dest, DATAGRAM, &taken, NGTCP2_WRITE_STREAM_FLAG_NONE,
                                      offering ? 0 : -1, offering ? &data : NULL, offering ? 1 : 0, now);
  if (written == NGTCP2_ERR_STREAM_DATA_BLOCKED)
    written = ngtcp2_conn_writev_stream(j->conn, &path.path, NULL, dest, DATAGRAM, NULL,
                                        NGTCP2_WRITE_STREAM_FLAG_NONE, -1, NULL, 0, now);
  if (taken > 0)
    j->taken += (uint64_t)taken;
  if (written > 0) {
    ngtcp2_conn_update_pkt_tx_time(j->conn, now);
    *number = number_of(j, &path.path);
  }
  return written;
}

int judge_read(judge *j, const uint8_t *packet, uint64_t len, int32_t number, uint64_t now) {
  ngtcp2_path_storage path;
  path_of(j, &path, number);
  return ngtcp2_conn_read_pkt(j->conn, &path.path, NULL, packet, (size_t)len, now);
}

/* Hands a client one of the ids our servers send with the keys. */
int judge_give(judge *j, uint64_t sequence, const uint8_t *id, const uint8_t *id_token) {
  ngtcp2_stateless_reset_token token;
  ngtcp2_cid cid;
  ngtcp2_cid_init(&cid, id, 8);
  memcpy(token.data, id_token, sizeof(token.data));
  ngtcp2_dcidtr_push_unused(&j->conn->dcid.dtr, sequence, &cid, &token);
  return ngtcp2_gaptr_push(&j->conn->dcid.seqgap, sequence, 1);
}

int judge_move(judge *j, int32_t number, uint64_t now) {
  ngtcp2_path_storage path;
  path_of(j, &path, number);
  return ngtcp2_conn_initiate_immediate_migration(j->conn, &path.path, now);
}

int judge_is_draining(const judge *j) { return j->conn->state == NGTCP2_CS_DRAINING; }

int64_t judge_reset(uint8_t *dest, uint64_t len, const uint8_t *id_token, const uint8_t *random, uint64_t randomlen) {
  ngtcp2_stateless_reset_token token;
  memcpy(token.data, id_token, sizeof(token.data));
  return ngtcp2_pkt_write_stateless_reset2(dest, (size_t)len, &token, random, (size_t)randomlen);
}

uint64_t judge_close_code(int error) { return ngtcp2_err_infer_quic_transport_error_code(error); }

uint64_t judge_expiry(const judge *j) { return ngtcp2_conn_get_expiry2(j->conn); }

int judge_expire(judge *j, uint64_t now) { return ngtcp2_conn_handle_expiry(j->conn, now); }

const char *judge_error(int code) { return ngtcp2_strerror(code); }
