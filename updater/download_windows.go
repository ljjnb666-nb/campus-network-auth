package main

import (
	"context"
	"crypto/sha256"
	"crypto/tls"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"os"
	"regexp"
	"strconv"
	"strings"
	"time"

	"chezhi.local/windowsupdater/updatefeed"
)

// Optional binary-pinned hostname for content-addressed installers only.
var packageMirrorHost string

var hostLabel = regexp.MustCompile(`^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$`)
var errDistributionInterrupted = errors.New("package distribution interrupted")
var errPackageResponse = errors.New("invalid package response")
var errRestartPartial = errors.New("package representation changed")

const transferIdleTimeout = 25 * time.Second

type transferEvent struct {
	Phase        string `json:"phase"`
	Downloaded   int64  `json:"downloaded"`
	Total        int64  `json:"total"`
	RetrySeconds int64  `json:"retry_seconds,omitempty"`
}

type resumeRecord struct {
	Offer  string
	Target string
	ETag   string
}

func strongETag(value string) string {
	if len(value) < 2 || len(value) > 512 || value[0] != '"' || value[len(value)-1] != '"' {
		return ""
	}
	for _, b := range []byte(value[1 : len(value)-1]) {
		if b <= 0x20 || b == 0x7f || b == '"' {
			return ""
		}
	}
	return value
}

func validDistributionHost(host string) bool {
	if len(host) > 253 || !strings.Contains(host, ".") || net.ParseIP(host) != nil {
		return false
	}
	for _, label := range strings.Split(host, ".") {
		if !hostLabel.MatchString(label) {
			return false
		}
	}
	return true
}

func mirrorOrigin(host string) (string, error) {
	if host == "" {
		return "", nil
	}
	if !validDistributionHost(host) || "https://"+host == distributionOrigin() {
		return "", errors.New("invalid package mirror hostname")
	}
	return "https://" + host, nil
}

func requestDistribution(ctx context.Context, client *http.Client, target string, offset int64, etag string) (*http.Response, error) {
	req, err := http.NewRequestWithContext(ctx, http.MethodGet, target, nil)
	if err != nil {
		return nil, err
	}
	req.Header.Set("Accept-Encoding", "identity")
	if offset != 0 {
		req.Header.Set("Range", fmt.Sprintf("bytes=%d-", offset))
		if etag != "" {
			req.Header.Set("If-Range", etag)
		}
	}
	return client.Do(req)
}

func downloadPackage(client *http.Client, partial *os.File, release updatefeed.Release, mirrorHost string) error {
	return downloadWithRetry(context.Background(), client, partial, release, mirrorHost, nil)
}

func downloadWithRetry(ctx context.Context, client *http.Client, partial *os.File, release updatefeed.Release, mirrorHost string, report func(transferEvent)) error {
	mirror, err := mirrorOrigin(mirrorHost)
	if err != nil {
		return err
	}
	path := "/packages/" + release.PackageSHA256 + ".exe"
	target := distributionOrigin() + path
	recordPath := partial.Name() + ".resume"
	var record resumeRecord
	if _, err := loadCheckpoint(recordPath, &record); err != nil {
		return err
	}
	approved := offerDigest(release)
	if !validResumeSource(record.Target) {
		var validLegacy bool
		for _, source := range []string{target, mirror + path} {
			if record.Target == source && strings.HasPrefix(source, "https://") {
				record.Target = resumeSourceID(source)
				validLegacy = true
				break
			}
		}
		if !validLegacy || record.Offer != approved {
			if err := resetPartial(partial); err != nil {
				return err
			}
			record = resumeRecord{}
		}
		if err := saveCheckpoint(recordPath, record); err != nil {
			return err
		}
	}
	if record.Offer != "" && record.Offer != approved {
		if err := resetPartial(partial); err != nil {
			return err
		}
		record = resumeRecord{}
	}
	initial, statErr := partial.Stat()
	if statErr != nil {
		return statErr
	}
	budget := transferBudget{high: initial.Size()}
	for delay := time.Second; ; delay = nextTransferDelay(delay) {
		if err := ctx.Err(); err != nil {
			return err
		}
		err = downloadAttempt(ctx, client, partial, release.Bytes, target, approved, &record, report)
		if errors.Is(err, errRestartPartial) {
			// Retry from zero once. A response to a full GET cannot ask for a reset.
			err = downloadAttempt(ctx, client, partial, release.Bytes, target, approved, &record, report)
		}
		if !errors.Is(err, errDistributionInterrupted) {
			return err
		}
		info, statErr := partial.Stat()
		if statErr != nil {
			return statErr
		}
		if !budget.retry(info.Size()) {
			return err
		}
		if mirror != "" && target == distributionOrigin()+path {
			target = mirror + path
			continue
		}
		target = distributionOrigin() + path
		if err := waitTransferRetry(ctx, delay, info.Size(), release.Bytes, report); err != nil {
			return err
		}
	}
}

func validResumeSource(value string) bool {
	if value == "" {
		return true
	}
	if len(value) != 64 {
		return false
	}
	for _, b := range value {
		if (b < '0' || b > '9') && (b < 'a' || b > 'f') {
			return false
		}
	}
	return true
}

func resumeSourceID(target string) string { return fmt.Sprintf("%x", sha256.Sum256([]byte(target))) }

// Limit consecutive interrupted attempts, including source switches. Only
// new bytes beyond the high-water mark renew the budget.
type transferBudget struct {
	high     int64
	failures int
}

func (b *transferBudget) retry(size int64) bool {
	if size > b.high {
		b.high, b.failures = size, 0
	}
	b.failures++
	return b.failures <= 8
}

func nextTransferDelay(delay time.Duration) time.Duration {
	return min(delay*2, 30*time.Second)
}

func waitTransferRetry(ctx context.Context, delay time.Duration, downloaded, total int64, report func(transferEvent)) error {
	if report != nil {
		report(transferEvent{"reconnecting", downloaded, total, int64(delay / time.Second)})
	}
	timer := time.NewTimer(delay)
	defer timer.Stop()
	select {
	case <-ctx.Done():
		return ctx.Err()
	case <-timer.C:
		return nil
	}
}

type packageBody struct {
	io.Reader
	idle *time.Timer
}

func (b packageBody) Read(p []byte) (int, error) {
	n, err := b.Reader.Read(p)
	if n > 0 {
		b.idle.Reset(transferIdleTimeout)
	}
	if err != nil && !errors.Is(err, io.EOF) {
		err = errDistributionInterrupted
	}
	return n, err
}

func resetPartial(partial *os.File) error {
	if err := partial.Truncate(0); err != nil {
		return err
	}
	return partial.Sync()
}

func temporaryHTTP(status int) bool {
	switch status {
	case http.StatusRequestTimeout, http.StatusTooManyRequests, http.StatusTooEarly,
		http.StatusInternalServerError, http.StatusBadGateway, http.StatusServiceUnavailable, http.StatusGatewayTimeout:
		return true
	default:
		return false
	}
}

func distributionError(err error) error {
	var certificate *tls.CertificateVerificationError
	var tlsHeader tls.RecordHeaderError
	var alert tls.AlertError
	if errors.As(err, &certificate) || errors.As(err, &tlsHeader) || errors.As(err, &alert) || errors.Is(err, http.ErrSchemeMismatch) {
		return fmt.Errorf("%w: transport identity check failed", errPackageResponse)
	}
	return errDistributionInterrupted
}

func downloadAttempt(ctx context.Context, client *http.Client, partial *os.File, total int64, target, approved string, record *resumeRecord, report func(transferEvent)) error {
	info, err := partial.Stat()
	if err != nil {
		return err
	}
	offset := info.Size()
	if offset == total {
		return nil
	}
	if offset > total {
		return errors.New("partial package exceeds signed size")
	}
	var etag string
	sourceID := resumeSourceID(target)
	if record.Target == sourceID {
		etag = strongETag(record.ETag)
	}
	request, cancel := context.WithCancel(ctx)
	defer cancel()
	idle := time.AfterFunc(transferIdleTimeout, cancel)
	defer idle.Stop()
	res, err := requestDistribution(request, client, target, offset, etag)
	if err != nil {
		if ctx.Err() != nil {
			return ctx.Err()
		}
		return distributionError(err)
	}
	defer res.Body.Close()
	if temporaryHTTP(res.StatusCode) {
		return fmt.Errorf("%w: HTTP %d", errDistributionInterrupted, res.StatusCode)
	}
	if len(res.Header.Values("Content-Range")) > 1 || len(res.Header.Values("ETag")) > 1 {
		return fmt.Errorf("%w: duplicate representation metadata", errPackageResponse)
	}
	if encoding := res.Header.Get("Content-Encoding"); encoding != "" && !strings.EqualFold(encoding, "identity") {
		return fmt.Errorf("%w: unexpected content encoding", errPackageResponse)
	}
	responseTag := strongETag(res.Header.Get("ETag"))
	if res.StatusCode == http.StatusPartialContent && offset > 0 {
		expected := fmt.Sprintf("bytes %d-%d/%d", offset, total-1, total)
		if res.Header.Get("Content-Range") != expected {
			return fmt.Errorf("%w: invalid resume range", errPackageResponse)
		}
		if etag != "" && res.Header.Get("ETag") != "" && responseTag != etag {
			if err := resetPartial(partial); err != nil {
				return err
			}
			return errRestartPartial
		}
		if responseTag == "" {
			responseTag = etag
		}
	} else if res.StatusCode == http.StatusOK {
		if res.Header.Get("Content-Range") != "" {
			return fmt.Errorf("%w: unexpected content range", errPackageResponse)
		}
		offset = 0
	} else if res.StatusCode == http.StatusRequestedRangeNotSatisfiable && offset > 0 &&
		res.Header.Get("Content-Range") == "bytes */"+strconv.FormatInt(total, 10) {
		if err := resetPartial(partial); err != nil {
			return err
		}
		return errRestartPartial
	} else {
		return fmt.Errorf("%w: unexpected HTTP %d", errPackageResponse, res.StatusCode)
	}
	remaining := total - offset
	if res.ContentLength >= 0 && res.ContentLength != remaining {
		return fmt.Errorf("%w: package response length mismatch", errPackageResponse)
	}
	if _, err := partial.Seek(offset, io.SeekStart); err != nil {
		return err
	}
	if offset == 0 {
		if err := resetPartial(partial); err != nil {
			return err
		}
	}
	next := resumeRecord{approved, sourceID, responseTag}
	if *record != next {
		if err := saveCheckpoint(partial.Name()+".resume", next); err != nil {
			return err
		}
		*record = next
	}
	now := time.Now()
	progress := &downloadProgress{downloaded: offset, total: total, reported: now, report: report}
	if report != nil {
		report(transferEvent{"downloading", offset, total, 0})
	}
	writer := io.MultiWriter(partial, progress)
	body := packageBody{res.Body, idle}
	written, err := io.Copy(writer, io.LimitReader(body, remaining))
	if err == nil && written == remaining {
		extra, endErr := io.Copy(io.Discard, io.LimitReader(body, 1))
		if extra != 0 {
			return errors.Join(fmt.Errorf("%w: package download exceeds signed size", errPackageResponse), resetPartial(partial))
		}
		err = endErr
	}
	if err != nil && !errors.Is(err, errDistributionInterrupted) {
		return err
	}
	if err != nil && written == remaining {
		// A full byte count alone cannot establish that the response ended.
		if err := partial.Truncate(total - 1); err != nil {
			return err
		}
	}
	if syncErr := partial.Sync(); syncErr != nil {
		return syncErr
	}
	if ctx.Err() != nil {
		return ctx.Err()
	}
	if err != nil || written < remaining {
		return errDistributionInterrupted
	}
	return nil
}
