package main

import (
	"context"
	"crypto/tls"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"os"
	"regexp"
	"strings"
	"time"

	"chezhi.local/windowsupdater/updatefeed"
)

// Optional binary-pinned hostname for content-addressed installers only.
var packageMirrorHost string

var hostLabel = regexp.MustCompile(`^[a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?$`)
var errDistributionInterrupted = errors.New("package distribution interrupted")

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

func distributionResponse(client *http.Client, target string, offset int64) (*http.Response, error) {
	req, err := http.NewRequest(http.MethodGet, target, nil)
	if err != nil {
		return nil, err
	}
	req.Header.Set("Accept-Encoding", "identity")
	if offset != 0 {
		req.Header.Set("Range", fmt.Sprintf("bytes=%d-", offset))
	}
	return client.Do(req)
}

func downloadPackage(client *http.Client, partial *os.File, release updatefeed.Release, mirrorHost string) error {
	mirror, err := mirrorOrigin(mirrorHost)
	if err != nil {
		return err
	}
	path := "/packages/" + release.PackageSHA256 + ".exe"
	err = downloadAttempt(client, partial, release.Bytes, distributionOrigin()+path)
	if errors.Is(err, errDistributionInterrupted) && mirror != "" {
		err = downloadAttempt(client, partial, release.Bytes, mirror+path)
	}
	return err
}

type packageBody struct{ io.Reader }

func (b packageBody) Read(p []byte) (int, error) {
	n, err := b.Reader.Read(p)
	if err != nil && !errors.Is(err, io.EOF) && !errors.Is(err, context.Canceled) {
		err = errDistributionInterrupted
	}
	return n, err
}

func downloadAttempt(client *http.Client, partial *os.File, total int64, target string) error {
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
	res, err := distributionResponse(client, target, offset)
	if err != nil {
		var certificate *tls.CertificateVerificationError
		if errors.As(err, &certificate) || errors.Is(err, context.Canceled) {
			return err
		}
		return errDistributionInterrupted
	}
	defer res.Body.Close()
	if res.StatusCode >= 500 && res.StatusCode <= 599 {
		return fmt.Errorf("%w: HTTP %d", errDistributionInterrupted, res.StatusCode)
	}
	if res.StatusCode == http.StatusPartialContent && offset > 0 {
		expected := fmt.Sprintf("bytes %d-%d/%d", offset, total-1, total)
		if res.Header.Get("Content-Range") != expected {
			return errors.New("invalid resume range")
		}
	} else if res.StatusCode == http.StatusOK {
		offset = 0
	} else {
		return errors.New("unexpected package response")
	}
	remaining := total - offset
	if res.ContentLength >= 0 && res.ContentLength != remaining {
		return errors.New("package response length mismatch")
	}
	if _, err := partial.Seek(offset, io.SeekStart); err != nil {
		return err
	}
	if offset == 0 {
		if err := partial.Truncate(0); err != nil {
			return err
		}
	}
	now := time.Now()
	progress := &downloadProgress{downloaded: offset, total: total, started: now, reported: now}
	writer := io.MultiWriter(partial, progress)
	written, err := io.Copy(writer, io.LimitReader(packageBody{res.Body}, remaining+1))
	if written > remaining {
		return errors.Join(errors.New("package download exceeds signed size"), partial.Truncate(0))
	}
	if err != nil && !errors.Is(err, errDistributionInterrupted) {
		return err
	}
	if syncErr := partial.Sync(); syncErr != nil {
		return syncErr
	}
	if err != nil || written < remaining {
		return errDistributionInterrupted
	}
	return nil
}
